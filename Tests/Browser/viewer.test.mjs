import assert from "node:assert/strict";
import { once } from "node:events";
import { spawn, spawnSync } from "node:child_process";
import { mkdtemp, writeFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { resolve } from "node:path";
import { test } from "node:test";
import { chromium } from "playwright";

const executable = process.env.QS_TEST_TOOL;
const container = process.env.QS_TEST_CONTAINER;
const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !key.startsWith("QS_")));

async function exercise(url, prefix, readOnly) {
    const browser = await chromium.launch();
    try {
        const page = await browser.newPage({ viewport: { width: 1280, height: 900 } });
        const errors = [];
        page.on("pageerror", e => errors.push(e.message));
        page.on("response", r => { if (r.status() >= 400) errors.push(r.status() + " " + r.url()); });
        await page.goto(url);
        await page.locator('.app-shell[data-interactive="true"] .run-row').first().waitFor({ timeout: 15000 });
        assert.equal(new URL(page.url()).pathname, prefix);
        assert.equal(await page.locator("h1").innerText(), "Playground");
        assert.ok(await page.locator(".brand-symbol").evaluate(img => img.naturalWidth > 0));
        assert.equal(await page.locator(".access-mode").count(), readOnly ? 1 : 0);
        await page.locator('.primary-nav a[href*="/jobs"]').click();
        await page.getByRole("link", { name: "sync-orders", exact: true }).waitFor();
        assert.equal(await page.locator(".record-table .record-actions button.button-secondary").count() > 0, !readOnly);
        assert.deepEqual(errors, []);
        assert.equal((await fetch(url, { headers: { Origin: "https://foreign.invalid" } })).status, 403);
    } finally { await browser.close(); }
}

if (executable) {
    test("installed command serves its own assets to an interactive circuit outside the repository", { timeout: 40000 }, async t => {
        const dir = await mkdtemp(resolve(tmpdir(), "qs-viewer-"));
        // Unrelated appsettings in the current directory must never configure the installed viewer.
        await writeFile(resolve(dir, "appsettings.json"), '{ "Api": "https://ignored.invalid", "Kestrel": {} }');
        const child = spawn(executable, ["--demo", "--port", "0", "--language", "fr", "--path", "/operations"],
            { cwd: dir, env, stdio: ["ignore", "pipe", "pipe"] });
        t.after(async () => {
            if (child.exitCode === null && !child.signalCode) {
                const exited = once(child, "exit");
                child.kill("SIGKILL");
                await exited;
            }
            await rm(dir, { recursive: true, force: true, maxRetries: 3 });
        });
        let log = "";
        const url = await new Promise((ok, fail) => {
            const timeout = setTimeout(() => fail(new Error("Timed out starting CLI")), 12000);
            child.once("error", fail);
            child.once("exit", () => { clearTimeout(timeout); fail(new Error("CLI stopped")); });
            child.stdout.on("data", data => {
                log += data;
                const match = /Quartz Supervisor · (http:\/\/127\.0\.0\.1:\d+)/.exec(log);
                if (match) { clearTimeout(timeout); ok(match[1]); }
            });
        });
        await exercise(url, "/operations/", false);
    });

    test("invalid viewer settings fail closed without printing credentials", { timeout: 25000 }, () => {
        for (const args of [
            ["--api", "http://orders.example.test/quartz-api"],
            ["--api", "https://example.test?test=private-test-value"],
            ["--api", "test=https://example.test", "--api", "test=https://example.test"],
            ["--demo", "--api", "https://example.test"],
            ["--demo", "--allow-control"],
            ["--token", "private-test-value"],
            ["--port", "70000", "--demo"],
            ["--config", "./missing-viewer-file.json"]
        ]) {
            const result = spawnSync(executable, args, {
                env: { ...env, QS_TOKEN: "private-test-value", QS_CONTAINER: "true" },
                timeout: 4000, encoding: "utf8"
            });
            assert.equal(result.status, 2, args[0]);
            assert.doesNotMatch(result.stdout + result.stderr, /private-test-value/);
        }
    });
}

if (container) test("the container demo serves a read-only dashboard", { timeout: 40000 },
    async () => exercise(container, "/quartz-supervisor/", true));

if (!container && !executable) throw new Error("Provide QS_TEST_TOOL or QS_TEST_CONTAINER.");
