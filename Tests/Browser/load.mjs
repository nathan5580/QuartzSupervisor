// Every same-origin frame runs the installed Blazor client and opens its own SignalR socket.
// Only the disposable scheduler spawned here can be selected. No URL or credentials are accepted.
import assert from "node:assert/strict";
import { once } from "node:events";
import { spawn } from "node:child_process";
import { dirname } from "node:path";
import { setTimeout as delay } from "node:timers/promises";
import { fileURLToPath } from "node:url";
import { chromium } from "playwright";

const clients = Number(process.argv[2] ?? "200");
const jobs = Number(process.argv[3] ?? "10000");
assert(Number.isInteger(clients) && clients > 0 && clients <= 300);
assert(Number.isInteger(jobs) && jobs >= 50 && jobs <= 20000);
const file = fileURLToPath(new URL("../Performance/bin/Release/net11.0/Performance.dll", import.meta.url));
const server = spawn("dotnet", [file, "--serve", "--jobs", String(jobs), "--triggers", "5"], {
    cwd: dirname(file), stdio: ["ignore", "pipe", "pipe"]
});
let log = "", browser;
server.stderr.on("data", chunk => { log += chunk; });
const results = { clients, jobs, triggers: jobs * 5 };
const started = performance.now();
try {
    const base = await new Promise((ok, fail) => {
        const deadline = setTimeout(() => fail(new Error("Benchmark startup timeout")), 45000);
        server.once("error", fail);
        server.once("exit", () => { clearTimeout(deadline); fail(new Error("Benchmark stopped")); });
        server.stdout.on("data", chunk => {
            log += chunk;
            const url = /Benchmark URL (http:\/\/127\.0\.0\.1:\d+)/.exec(log);
            if (url) { clearTimeout(deadline); ok(url[1]); }
        });
    });
    const counts = async () => (await fetch(base + "/counts")).json();
    async function until(description, check, ms = 75000) {
        const start = performance.now();
        do {
            if (await check()) return Math.round(performance.now() - start);
            await delay(50);
        } while (performance.now() - start < ms);
        throw new Error(description + " " + JSON.stringify(await counts()));
    }
    const errors = [];
    let sockets = 0, closed = 0;
    const pages = [];
    browser = await chromium.launch();
    for (let n = 0; n < Math.ceil(clients / 40); n++) {
        const page = await browser.newPage({ viewport: { width: 1100, height: 800 } });
        page.on("websocket", ws => {
            if (new URL(ws.url()).pathname !== "/quartz-supervisor/_blazor") return;
            sockets++;
            ws.on("close", () => { closed++; });
        });
        page.on("pageerror", e => errors.push(e.message));
        page.on("console", e => { if (e.type() === "error") errors.push(e.text().slice(0, 220)); });
        page.on("response", r => { if (r.status() >= 400) errors.push(r.status() + " " + new URL(r.url()).pathname); });
        await page.goto(base);
        pages.push(page);
    }
    async function matching(status) {
        const data = await Promise.all(pages.map(page => page.evaluate(expected => {
            const selector = '.app-shell[data-interactive="true"] .page-title [data-state="' + expected + '"]';
            return [...document.querySelectorAll("iframe")].filter(f => f.contentDocument?.querySelector(selector)).length;
        }, status)));
        return data.reduce((a, b) => a + b, 0);
    }
    results.before = await counts();
    const onboarding = performance.now();
    const batch = Math.min(20, clients);
    for (let i = 0; i < clients; i += batch) {
        const end = Math.min(i + batch, clients);
        const page = pages[Math.floor(i / 40)];
        await page.evaluate(total => {
            for (let n = 0; n < total; n++) {
                const frame = document.createElement("iframe");
                frame.style.cssText = "position:absolute;inset:0;width:1080px;height:780px;border:0";
                frame.src = "/quartz-supervisor/";
                document.body.appendChild(frame);
            }
        }, end - i);
        await until("Waiting for " + end + " connections", async () => {
            assert.deepEqual(errors.slice(0, 3), []);
            return (await counts()).up === end && (await matching("Running")) === end;
        });
        if (end % 40 === 0) console.error("Connected " + end + " / " + clients);
    }
    results.connectMs = Math.round(performance.now() - onboarding);
    results.connected = await counts();
    assert.equal(results.connected.open, clients);
    assert.equal(sockets, clients);
    const operator = pages[0].frameLocator("iframe").last();
    await operator.getByRole("button", { name: "Standby", exact: true }).click();
    const accept = operator.locator("#qs-confirm[open] [value=accept]");
    await accept.waitFor();
    async function broadcast(button, state) {
        const begin = performance.now();
        await button.click();
        await until("Waiting for all frames to show " + state, async () => (await matching(state)) === clients);
        return Math.round(performance.now() - begin);
    }
    results.standbyMs = await broadcast(accept, "Standby");
    results.resumeMs = await broadcast(operator.getByRole("button", { name: "Start scheduler" }), "Running");
    results.resumed = await counts();
    assert.equal(results.resumed.up, clients);
    assert.equal(closed, 0);
    assert.equal(sockets, clients);
    assert.deepEqual(errors.slice(0, 3), []);
    results.sockets = sockets;
    await browser.close();
    browser = null;
    results.disconnectMs = await until("Waiting for disconnect and circuit disposal", async () => {
        const { up, open } = await counts();
        return up === 0 && open === 0;
    });
    results.after = await counts();
    assert.doesNotMatch(log, /Unhandled exception in circuit|fail:|crit:/);
    results.totalMs = Math.round(performance.now() - started);
    console.log(JSON.stringify(results));
} catch (error) {
    console.error(log.slice(-2400));
    throw error;
} finally {
    await browser?.close();
    if (server.exitCode === null && !server.signalCode) {
        const stopped = once(server, "exit");
        const timeout = setTimeout(() => server.kill("SIGKILL"), 7000);
        server.kill("SIGTERM");
        await stopped;
        clearTimeout(timeout);
    }
}
