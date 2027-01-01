import assert from "node:assert/strict";
import { once } from "node:events";
import { spawn } from "node:child_process";
import { readFile, mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { resolve, dirname } from "node:path";
import { fileURLToPath } from "node:url";
import { test } from "node:test";
import { chromium, request, webkit } from "playwright";

const repo = fileURLToPath(new URL("../../", import.meta.url));
const engine = process.env.BROWSER === "webkit" ? webkit : chromium;

const browsers = new WeakMap();

async function start(t, path, env = {}) {
    const file = resolve(repo, path);
    const viewer = file.endsWith("QuartzSupervisor.Standalone.dll") && process.env.QS_TEST_TOOL;
    const args = viewer ? ["--port", "0", "--allow-control"] : [file, "--urls", "http://127.0.0.1:0"];
    if (viewer) {
        const toolEnv = {};
        for (const [key, value] of Object.entries(env)) {
            const match = /^Apis__(.+)__Url$/.exec(key);
            if (match) args.push("--api", match[1] + "=" + value);
            else if (key.startsWith("Apis__")) toolEnv["QS_" + key] = value;
        }
        env = toolEnv;
    }
    const child = spawn(viewer || "dotnet", args, {
        cwd: dirname(file), stdio: ["ignore", "pipe", "pipe"],
        env: { ...process.env, Logging__LogLevel__Microsoft: "Warning", "Logging__LogLevel__Microsoft.Hosting.Lifetime": "Information", ...env }
    });
    let log = "";
    child.stderr.on("data", chunk => { log += chunk; });
    t.after(async () => {
        await browsers.get(t)?.close();
        if (child.exitCode === null && !child.signalCode) {
            const exit = once(child, "exit");
            child.kill("SIGKILL");
            await exit;
        }
        assert.doesNotMatch(log, /Unhandled exception in circuit/);
    });
    return new Promise((ok, fail) => {
        const deadline = setTimeout(() => fail(new Error("Host startup timed out\n" + log)), 20000);
        child.once("error", fail);
        child.once("exit", () => { clearTimeout(deadline); fail(new Error("Host stopped\n" + log)); });
        child.stdout.on("data", chunk => {
            log += chunk;
            const url = /Now listening on: (http:\/\/127\.0\.0\.1:\d+)/.exec(log);
            if (url) { clearTimeout(deadline); ok(url[1]); }
        });
    });
}

async function open(t, url, options = {}) {
    const browser = await engine.launch();
    browsers.set(t, browser);
    const page = await browser.newPage({ viewport: { width: 1280, height: 900 }, colorScheme: "light", ...options });
    const errors = [], sockets = [];
    page.setDefaultTimeout(12000);
    page.on("pageerror", e => errors.push(e.message));
    page.on("console", e => { if (e.type() === "error") errors.push(e.text()); });
    const socket = page.waitForEvent("websocket");
    page.on("websocket", ws => sockets.push(new URL(ws.url()).pathname));
    t.after(() => {
        assert.deepEqual(errors, []);
        assert.ok(sockets.includes(new URL(url).pathname + "_blazor"));
    });
    await page.goto(url);
    await socket;
    // The server-rendered markup may precede the interactive circuit.
    await page.locator('.app-shell[data-interactive="true"]').waitFor();
    await page.locator("main h1").waitFor();
    await page.locator(".theme-toggle").click();
    await page.locator('[data-theme="dark"]').waitFor({ state: "attached" });
    return page;
}

for (const tfm of ["net11.0", "net10.0"]) {
    test("published NuGet API with PathBase, assets and live controls on " + tfm, { timeout: 60000 }, async t => {
        const server = await start(t, "artifacts/browser/" + tfm + "/Consumer.dll");
        const url = server + "/acme/admin/schedules/";
        assert.equal(await (await fetch(server + "/acme/ping")).text(), "pong");
        const page = await open(t, url);
        assert.equal(await page.locator("h1").innerText(), "Consumer");
        assert.ok(await page.locator(".brand-symbol").evaluate(img => img.naturalWidth > 0));
        await page.locator('.primary-nav a[href*="/jobs"]').click();
        await page.getByRole("button", { name: "Run now · sample (DEFAULT)" }).click();
        await page.locator(".notice-success").waitFor();
        await page.locator('.primary-nav a[href*="/timeline"]').click();
        await page.locator(".vis-item").first().waitFor();
        await page.locator(".brand").click();
        await page.locator(".run-row").first().waitFor();
        const standby = page.locator(".overview-heading").getByRole("button", { name: "Standby", exact: true });
        await standby.click();
        await page.locator("#qs-confirm[open]").waitFor();
        await page.keyboard.press("Escape");
        await page.locator("#qs-confirm").waitFor({ state: "hidden" });
        await page.locator('.page-title [data-state="Running"]').waitFor();
        await standby.click();
        await page.locator("#qs-confirm[open] [value=accept]").click();
        await page.getByRole("button", { name: "Start scheduler" }).click();
        await page.locator('.page-title [data-state="Running"]').waitFor();
    });
}

test("a second confirmation never consumes the close event of its predecessor", { timeout: 30000 }, async t => {
    const server = await start(t, "artifacts/browser/net11.0/Consumer.dll");
    const page = await open(t, server + "/acme/admin/schedules/");
    const decisions = await page.evaluate(async () => {
        const dialog = document.querySelector("#qs-confirm");
        const confirm = window.quartzSupervisorConfirm;
        const first = confirm("First", "A", "Accept");
        dialog.close("cancel");
        const second = confirm("Second", "B", "Accept");
        const cancelled = await first;
        if (!dialog.open || dialog.querySelector("#confirm-title").textContent !== "Second")
            throw new Error("Missing second prompt");
        dialog.querySelector("[value=accept]").click();
        return [cancelled, await second];
    });
    assert.deepEqual(decisions, [false, true]);
});

test("optional archive, live updates and analysis share the packaged application", { timeout: 60000 }, async t => {
    const dir = await mkdtemp(resolve(tmpdir(), "quartz-archive-"));
    const server = await start(t, "artifacts/browser/net11.0/Consumer.dll", { TestArchive: resolve(dir, "host.sqlite") });
    t.after(() => rm(dir, { recursive: true, force: true, maxRetries: 3 }));
    const url = server + "/acme/admin/schedules/";
    const page = await open(t, url);
    await page.locator('.primary-nav a[href*="/jobs"]').click();
    await page.getByRole("button", { name: "Run now · sample (DEFAULT)" }).click();
    await page.locator(".notice-success").waitFor();
    await page.locator(".brand").click();
    await page.getByRole("link", { name: "Archive", exact: true }).first().click();
    await page.locator(".archive").waitFor();
    for (let i = 0; i < 20 && !await page.locator(".archive-row").count(); i++) {
        await page.waitForTimeout(300);
        await page.getByRole("button", { name: "Refresh", exact: true }).click();
    }
    await page.locator(".archive-row").filter({ hasText: "sample" }).first().waitFor();
    await page.getByRole("searchbox", { name: "Filter loaded records" }).fill("wrong-target");
    await page.locator(".archive-row").first().waitFor({ state: "hidden" });
    await page.getByRole("button", { name: "Connection", exact: true }).click();
    await page.locator(".archive-row").filter({ hasText: "Running" }).first().waitFor();
    await page.goto(url + "insights");
    await page.getByText(/Includes retained runs/).waitFor();
});

const embedded = "Samples/Embedded/bin/Release/net11.0/Embedded.dll";

test("the first viewport shows controls, the next job, the chart and actual activity", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, { ASPNETCORE_ENVIRONMENT: "Development" });
    const page = await open(t, server + "/quartz-supervisor/", { viewport: { width: 1366, height: 768 } });
    await page.locator(".run-list .run-row").first().waitFor();
    await page.locator(".schedule-list .signal-row").first().waitFor();
    await page.evaluate(() => document.fonts.ready);
    const visible = async selector => page.locator(selector).evaluateAll(rows => rows.filter(row => {
        const { top, bottom, height } = row.getBoundingClientRect();
        return height > 0 && top >= 0 && bottom <= innerHeight;
    }).length);
    assert.equal(await visible(".overview .trend"), 1);
    assert.equal(await visible(".activity-filters button"), 3);
    assert.ok(await visible(".signal-row") >= 2);
    assert.ok(await visible(".run-row") >= 1);
    assert.doesNotMatch(await page.locator(".countdown").innerText(), /undefined|NaN/);
    for (const [width, height] of [[900, 768], [768, 1024], [680, 768], [375, 667]]) {
        await page.setViewportSize({ width, height });
        assert.equal(await visible(".poster-job"), 1, "next job at " + width);
        assert.equal(await visible(".overview .trend"), 1, "trend at " + width);
        assert.ok(await visible(".run-row") >= 1, "activity at " + width);
        assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    }
    await page.setViewportSize({ width: 390, height: 844 });
    assert.equal(await visible(".poster-job"), 1);
    assert.equal(await visible(".overview .trend"), 1);
    assert.equal(await visible(".activity-filters button"), 3);
    assert.ok(await visible(".run-row") >= 1);
    const toggle = page.locator(".schedule-toggle");
    assert.equal(await toggle.getAttribute("aria-expanded"), "false");
    assert.equal(await visible(".signal-row"), 0);
    await toggle.click();
    await page.locator(".schedule-toggle[aria-expanded=true]").waitFor();
    assert.ok(await visible(".signal-row") >= 2);
    await toggle.click();
    await page.locator(".activity-filters button").last().click();
    await page.locator(".activity-filters button:last-child[aria-pressed=true]").waitFor();
    assert.equal(await page.locator('.run-list .run-row:not([data-state="Failed"])').count(), 0);
    await page.locator('.primary-nav a[data-section="jobs"]').click();
    await page.locator(".record-table tbody tr").first().waitFor();
    assert.ok(await visible(".record-table tbody tr") >= 2);
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
});

test("search, filters, actions, metrics, export and narrow screens", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, { ASPNETCORE_ENVIRONMENT: "Development" });
    const page = await open(t, server + "/quartz-supervisor/");
    await page.locator("#open-finder").focus();
    await page.keyboard.press("Control+k");
    await page.locator("#quick-search").fill("heart");
    await page.keyboard.press("Escape");
    await page.locator("#qs-finder").waitFor({ state: "hidden" });
    await page.locator("#open-finder:focus").waitFor();
    await page.keyboard.press("Control+k");
    await page.locator("#quick-search").fill("heart");
    await page.locator('.finder-list a[href*="/job?"]').first().waitFor();
    await page.keyboard.press("Enter");
    await page.waitForURL(/\/job\?/);
    await page.locator("main h1").filter({ hasText: "heartbeat" }).waitFor();
    // Focus as soon as the field appears, before Blazor's navigation focus round-trip.
    await page.evaluate(() => {
        const observer = new MutationObserver(() => {
            const field = document.getElementById("jobs-search");
            if (!field) return;
            observer.disconnect();
            field.focus();
        });
        observer.observe(document.body, { childList: true, subtree: true });
    });
    await page.locator('.primary-nav a[href*="/jobs"]').click();
    await page.locator("#jobs-search:focus").waitFor();
    await page.keyboard.type("heart");
    await page.waitForURL(/search=heart/);
    await page.waitForFunction(() => document.querySelectorAll(".record-table tbody tr").length === 1);
    assert.equal(await page.locator("#jobs-search:focus").inputValue(), "heart");
    assert.equal(await page.locator("tbody tr").count(), 1);
    await page.locator(".row-toggle").click();
    await page.locator(".row-popover:popover-open").getByText("Pause", { exact: true }).click();
    await page.locator("tbody .status-badge[data-state=Paused]").waitFor();
    await page.locator(".row-toggle").click();
    await page.locator(".row-popover:popover-open").getByText("Resume", { exact: true }).click();
    await page.locator(".notice-success").waitFor();
    await page.locator(".brand").click();
    await page.getByRole("button", { name: "1h", exact: true }).click();
    await page.getByRole("button", { name: /p95/ }).click();
    await page.locator(".stack .latency").first().waitFor({ state: "attached" });
    await page.locator(".trend-slot").last().click();
    await page.locator(".vis-timeline").waitFor();
    await page.locator('.primary-nav a[href*="/logs"]').click();
    await page.locator(".log-list li").first().waitFor();
    await page.getByRole("button", { name: "Pause feed" }).click();
    await page.getByRole("button", { name: "Resume feed" }).waitFor();
    const download = page.waitForEvent("download");
    await page.getByRole("button", { name: "Export JSON" }).click();
    const data = JSON.parse(await readFile(await (await download).path(), "utf8"));
    assert.equal(data.scheduler, "Operations");
    assert.ok(data.events.length > 0);
    for (const width of [320, 390, 834]) {
        await page.setViewportSize({ width, height: 844 });
        await page.locator(".brand").click();
        await page.locator(".trend").waitFor();
        for (const period of ["5m", "1h", "24h"]) {
            const button = page.getByRole("button", { name: period, exact: true });
            await button.click();
            await page.locator('.trend[aria-busy="false"] .filters [aria-pressed="true"]').filter({ hasText: period }).waitFor();
            await page.waitForFunction(() => {
                const bars = [...document.querySelectorAll(".trend-slot")];
                return bars.length > 4 && bars.every(bar => bar.getBoundingClientRect().width >= 24);
            });
        }
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    }
});

test("insights drill down by UTC slice and favorites survive a new circuit", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, { ASPNETCORE_ENVIRONMENT: "Development" });
    const page = await open(t, server + "/quartz-supervisor/");
    await page.getByRole("link", { name: "Insights", exact: true }).click();
    await page.locator(".report-run.compare").waitFor();
    await page.getByRole("button", { name: "24h", exact: true }).click();
    await page.locator(".heat-row").first().waitFor();
    await page.getByRole("button", { name: "p99", exact: true }).click();
    await page.locator(".report-plot button.trend-slot:enabled").last().click();
    await page.locator("#run-history:focus").waitFor();
    await page.locator(".report-history a.report-run").first().waitFor();
    await page.getByRole("button", { name: "Preview schedule" }).click();
    await page.locator(".forecast-group").first().waitFor();
    for (const width of [320, 390, 834]) {
        await page.setViewportSize({ width, height: 900 });
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
        assert.ok(await page.locator(".report-capacity").evaluate(e => e.clientHeight >= 28));
    }
    await page.getByRole("link", { name: "Jobs", exact: true }).first().click();
    await page.getByRole("link", { name: "heartbeat", exact: true }).click();
    await page.getByRole("button", { name: "Add favorite" }).click();
    await page.getByRole("button", { name: "Remove favorite" }).waitFor();
    await page.waitForFunction(() => Object.keys(localStorage).some(key => key.includes(".favorites.") && localStorage.getItem(key).includes("heartbeat")));
    await page.reload();
    await page.locator('.app-shell[data-interactive="true"] .bookmark[aria-pressed=true]').waitFor();
    await page.keyboard.press("Control+k");
    await page.locator(".pinned-job").filter({ hasText: "heartbeat" }).waitFor();
    await page.keyboard.press("Escape");
    await page.getByRole("button", { name: "Remove favorite" }).click();
    await page.getByRole("button", { name: "Add favorite" }).waitFor();
});

test("read-only browser never offers writes or a disabled event log", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, {
        ASPNETCORE_ENVIRONMENT: "Development", Dashboard__ReadOnly: "true", Dashboard__Logs__Enabled: "false"
    });
    const page = await open(t, server + "/quartz-supervisor/", { viewport: { width: 390, height: 844 }, reducedMotion: "reduce" });
    assert.equal(await page.locator('.primary-nav a[href*="/logs"]').count(), 0);
    assert.equal(await page.getByRole("button", { name: "Standby" }).count(), 0);
    await page.locator('.primary-nav a[href*="/jobs"]').click();
    await page.locator(".record-table tbody tr").first().waitFor();
    assert.equal(await page.locator(".record-table button[aria-label^=Run]").count(), 0);
    assert.equal(await page.getByText("Create job").count(), 0);
});

test("per-profile languages, theme and compact view work behind a host prefix", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, {
        ASPNETCORE_ENVIRONMENT: "Development",
        Dashboard__PathBase: "/portal",
        Dashboard__Branding__Title: "Production",
        Dashboard__Branding__Logo: "/_content/QuartzSupervisor/quartz-mark.svg",
        Dashboard__Branding__PrimaryColor: "#FFAA66",
        Dashboard__Branding__Language: "fr",
        Dashboard__Branding__Links__Help: "/help",
        Dashboard__Branding__ShowPoweredBy: "false"
    });
    const page = await open(t, server + "/portal/quartz-supervisor/", { viewport: { width: 375, height: 812 } });
    assert.equal(await page.locator("html").getAttribute("lang"), "fr");
    assert.equal(await page.locator(".brand-name").innerText(), "Production");
    assert.equal(await page.locator(".brand-symbol").getAttribute("src"), "/portal/_content/QuartzSupervisor/quartz-mark.svg");
    assert.equal(await page.locator(".primary-nav .active").innerText(), "Accueil");
    await page.evaluate(() => document.fonts.ready);
    for (const width of [430, 641, 961, 1024, 375]) {
        await page.setViewportSize({ width, height: 812 });
        const fits = await page.locator(".primary-nav").evaluate(nav => nav.scrollWidth <= nav.clientWidth + 1);
        assert.equal(fits, true, "French navigation at " + width);
    }
    await page.getByRole("link", { name: "Tâches", exact: true }).click();
    await page.locator("#jobs-state").selectOption("Paused");
    await page.waitForURL(/state=Paused/);
    await page.locator("#open-display").click();
    assert.equal(await page.locator("#qs-display nav a").count(), 1);
    assert.equal(await page.locator("#qs-display nav a").getAttribute("href"), "/portal/help");
    assert.ok((await page.locator("#display-language").boundingBox()).height >= 36);
    await page.locator("#display-density").selectOption("compact");
    await page.locator("#display-theme").selectOption("system");
    await page.locator("#display-apply").click();
    for (const language of ["de", "lb", "en", "fr"]) {
        await page.locator("#open-display").click();
        await page.locator("#display-language").selectOption(language);
        await page.locator("#language-note").waitFor();
        await page.locator("#display-apply").click();
        await page.locator('html[lang="' + language + '"] .app-shell[data-interactive="true"]').waitFor();
        assert.equal(await page.locator("#jobs-state").inputValue(), "Paused");
        assert.equal(await page.locator("html").getAttribute("data-density"), "compact");
        assert.equal(await page.locator("html").getAttribute("data-theme"), "light");
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    }
});

test("choose an existing job without leaving the schedule draft on desktop or mobile", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, { ASPNETCORE_ENVIRONMENT: "Development", Dashboard__Branding__Language: "fr" });
    const root = server + "/quartz-supervisor/";
    const page = await open(t, root, { viewport: { width: 1366, height: 768 } });
    await page.locator('.page-title [data-state="Running"]').filter({ hasText: "En service" }).waitFor();
    await page.goto(root + "trigger?create=true");
    await page.locator('.app-shell[data-interactive="true"] #trigger-name').waitFor();
    const fits = selector => page.locator(selector).evaluate(node => {
        const { top, bottom } = node.getBoundingClientRect();
        return top >= 0 && bottom <= innerHeight;
    });
    const preview = ".schedule-editor [type=submit]";
    await page.locator("#trigger-name").fill("month-end");
    await page.locator(".job-picker > button").click();
    const search = page.locator("#job-choices input");
    await search.fill("daily");
    await search.press("Enter");
    await page.locator(".job-choices button").filter({ hasText: "daily-summary" }).click();
    await page.waitForFunction(() => document.getElementById("trigger-job-name").value === "daily-summary");
    assert.equal(await page.locator("#trigger-job-group").inputValue(), "reports");
    assert.equal(await page.locator("#trigger-name").inputValue(), "month-end");
    await page.locator("#cron-pattern").selectOption("LastWeekday");
    await page.locator("#trigger-zone").fill("Europe/Luxembourg");
    await page.locator("#trigger-zone").blur();
    await page.evaluate(() => { window.scrollTo(0, 0); return document.fonts.ready; });
    assert.ok(await fits(preview));
    await page.locator(preview).click();
    await page.locator("#trigger-review-heading").waitFor();
    await page.locator(".overlap-warning").filter({ hasText: "report-every-minute" }).waitFor();
    assert.equal(await page.locator(".preview-list li").count(), 10);
    await page.locator(".schedule-editor .form-actions .button-secondary").click();
    await page.locator("#trigger-name").waitFor();
    assert.equal(await page.locator("#trigger-zone").inputValue(), "Europe/Luxembourg");
    assert.equal(await page.locator("#trigger-job-name").inputValue(), "daily-summary");
    assert.equal(await page.locator("#trigger-name").inputValue(), "month-end");
    await page.setViewportSize({ width: 390, height: 844 });
    await page.evaluate(() => window.scrollTo(0, 0));
    assert.ok(await fits("#trigger-zone"));
    await page.locator(".schedule-options-toggle").click();
    await page.locator("#trigger-priority").fill("8");
    await page.locator(".schedule-options-toggle").click();
    await page.locator(preview).click();
    await page.locator("#trigger-review-heading").waitFor();
    assert.equal(await page.locator(".schedule-review tr").filter({ hasText: "Priorité" }).locator("td").innerText(), "8");
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
});

test("visual cron builder keeps custom expressions and compares live schedules", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, { ASPNETCORE_ENVIRONMENT: "Development" });
    const root = server + "/quartz-supervisor/";
    const page = await open(t, root);
    await page.goto(root + "trigger?create=true&jobGroup=reports&jobName=daily-summary");
    await page.locator('.app-shell[data-interactive="true"]').waitFor();
    await page.locator("#trigger-name").fill("test-cron");
    const pattern = page.locator("#cron-pattern");
    const raw = page.locator("#trigger-cron");
    await pattern.selectOption("LastWeekday");
    await page.locator("#cron-clock").fill("08:45");
    await page.locator("#cron-clock").blur();
    await page.waitForFunction(() => document.getElementById("trigger-cron").value === "0 45 8 LW * ?");
    await pattern.selectOption("Weekly");
    await page.locator(".cron-days button").nth(1).click();
    await page.waitForFunction(() => document.getElementById("trigger-cron").value === "0 45 8 ? * MON,WED,THU,FRI");
    await page.locator("#trigger-zone").fill("Europe/Luxembourg");
    await page.locator("#trigger-zone").blur();
    await raw.fill("0 10 8 ? * MON#1");
    await page.locator("#trigger-name").focus();
    assert.equal(await raw.inputValue(), "0 10 8 ? * MON#1");
    await page.getByRole("button", { name: "Preview next 10 and review" }).click();
    await page.locator(".preview-list li strong").first().waitFor();
    assert.equal(await page.locator(".preview-list li").count(), 10);
    await page.locator(".preview-list .overlap").first().waitFor();
    assert.match(await page.locator(".preview-list").innerText(), /report-every-minute/);
    await page.getByRole("button", { name: "Back to editing" }).click();
    assert.equal(await raw.inputValue(), "0 10 8 ? * MON#1");
    await raw.fill("invalid");
    await page.locator(".cron-error").waitFor();
    await page.setViewportSize({ width: 360, height: 800 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
});

test("configure, run, cancel and remove an isolated job and its reviewed schedule", { timeout: 90000 }, async t => {
    const server = await start(t, embedded, { ASPNETCORE_ENVIRONMENT: "Development" });
    const page = await open(t, server + "/quartz-supervisor/");
    const button = name => page.getByRole("button", { name, exact: true });
    const link = name => page.getByRole("link", { name, exact: true });
    const confirm = () => page.locator("#qs-confirm[open] [value=accept]").click();

    await page.locator(".scheduler-settings").click();
    await button("Create calendar").click();
    await page.locator("#calendar-name").fill("closures");
    await page.locator("#calendar-dates").fill("2035-01-01");
    await button("Review trigger effects").click();
    await button("Create calendar").click();
    await confirm();
    await page.locator("article h3").getByText("closures").waitFor();

    await link("Jobs").click();
    await link("Create job").click();
    await page.locator("#job-type").selectOption("report");
    await page.locator("#job-name").fill("manual-report");
    await page.locator("#create-job-DurationSeconds").fill("25");
    await button("Create job").click();
    await link("Add trigger").click();
    assert.equal(await page.locator("#trigger-job-name").inputValue(), "manual-report");
    await page.locator("#trigger-name").fill("weekdays");
    await page.locator("#trigger-cron").fill("0 10 8 ? * MON-FRI");
    await page.locator("#trigger-calendar").selectOption("closures");
    await button("Preview next 10 and review").click();
    await page.locator("#trigger-review-heading").waitFor();
    assert.equal(await page.locator(".fire-time-list li").count(), 10);
    await button("Create trigger").click();
    await button("Pause trigger").click();
    await button("Resume trigger").click();
    await button("Edit schedule").click();
    await page.locator("#trigger-priority").fill("7");
    await button("Preview next 10 and review").click();
    await button("Save reviewed changes").click();
    await button("Edit schedule").waitFor();

    await link("Jobs").click();
    await button("Run now · manual-report (DEFAULT)").click();
    await page.locator("#run-job-DurationSeconds").fill("20");
    await button("Run now").click();
    await page.locator('[aria-labelledby="job-running-heading"] a').first().click();
    await button("Request cancellation").click();
    await confirm();
    await page.locator('main [data-state="Cancelled"]').waitFor();

    await link("Triggers").click();
    await link("weekdays").first().click();
    await page.locator("summary").getByText("Destructive actions").click();
    await button("Delete trigger…").click();
    await confirm();
    await page.waitForURL(/\/triggers\?/);
    await link("Jobs").click();
    await link("manual-report").first().click();
    await page.locator("summary").getByText("Destructive actions").click();
    await button("Delete job…").click();
    await confirm();
    await page.waitForURL(/\/jobs\?/);
    await page.locator(".scheduler-settings").click();
    await button("Delete calendar").click();
    await confirm();
    await page.getByText("No calendars registered.").waitFor();
});

test("SignalR carries another operator's command to the log and policies guard each browser", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, {
        ASPNETCORE_ENVIRONMENT: "Development",
        Dashboard__RequireAuthentication: "true",
        Dashboard__DemoAuthentication: "true",
        Dashboard__AuthenticationSchemes__0: "Demo",
        Dashboard__LogsPolicy: "Operate"
    });
    const url = server + "/quartz-supervisor/";
    const identity = async role => {
        const session = await request.newContext();
        try {
            const response = await session.post(server + "/demo/session", { headers: { "X-Dashboard-Demo-Role": role } });
            assert.equal(response.status(), 204);
            return { storageState: await session.storageState() };
        } finally { await session.dispose(); }
    };
    assert.equal((await fetch(url)).status, 401);
    const page = await open(t, url, await identity("operator"));
    await page.getByRole("link", { name: "Logs", exact: true }).click();
    await page.locator(".log-list").waitFor();
    await page.locator(".log-kind").selectOption("Command");
    await page.getByText("No events match these filters.").waitFor();
    const browser = browsers.get(t);
    const reader = await browser.newPage(await identity("reader"));
    await reader.goto(url);
    await reader.locator('.app-shell[data-interactive="true"] .trend').waitFor();
    assert.equal(await reader.locator('.primary-nav a[href*="/logs"]').count(), 0);
    assert.equal(await reader.getByRole("button", { name: "Standby" }).count(), 0);
    await reader.goto(url + "logs");
    await reader.getByText("This account cannot view the event log.").waitFor();
    const worker = await browser.newPage(await identity("operator"));
    await worker.goto(url + "jobs");
    await worker.locator('.app-shell[data-interactive="true"] tbody').waitFor();
    assert.equal(await worker.getByText("Create job").count(), 0);
    await worker.getByRole("button", { name: "Run now · heartbeat (operations)" }).click();
    await worker.locator(".notice-success").waitFor();
    await page.locator(".log-list li").filter({ hasText: "job.run accepted" }).first().waitFor();
    assert.equal(await page.evaluate(() => performance.getEntriesByType("navigation").length), 1);
});

test("standalone viewer isolates credentials and groups Quartz 3 and 4 APIs by alias", { timeout: 60000 }, async t => {
    const source = process.env.QUARTZ3_SAMPLE || "Samples/Quartz3Api/bin/Release/net11.0/Quartz3Api.dll";
    const native = process.env.QUARTZ4_SAMPLE || "Samples/Quartz4Api/bin/Release/net11.0/Quartz4Api.dll";
    const first = await start(t, source, { DemoToken: "sample-alpha-guard", Port: "0", AllowControl: "true" });
    const second = await start(t, native, { DemoToken: "sample-beta-guard", Port: "0" });
    assert.equal((await fetch(second + "/quartz-api/schedulers")).status, 401);
    const server = await start(t, "Samples/Standalone/bin/Release/net11.0/QuartzSupervisor.Standalone.dll", {
        Port: "0", AllowControl: "true",
        Apis__alpha__Url: first + "/quartz-api", Apis__alpha__Environment: "Staging", Apis__alpha__Token: "sample-alpha-guard",
        Apis__beta__Url: second + "/quartz-api", Apis__beta__Environment: "Production", Apis__beta__Token: "sample-beta-guard", Apis__beta__ReadOnly: "true"
    });
    assert.equal((await fetch(server, { headers: { Origin: "https://foreign.invalid" } })).status, 403);
    const page = await open(t, server + "/quartz-supervisor/");
    await page.locator('.source-list[aria-busy="false"] .source-link').first().waitFor();
    const links = page.locator(".source-link");
    assert.equal(await links.count(), 2);
    await page.evaluate(() => document.fonts.ready);
    for (const [width, height] of [[768, 1024], [390, 844]]) {
        await page.setViewportSize({ width, height });
        const rows = await page.locator(".source-row").evaluateAll(items => items.filter(item => {
            const box = item.getBoundingClientRect();
            return box.height > 0 && box.top >= 0 && box.bottom <= innerHeight;
        }).length);
        assert.equal(rows, 2, "both services at " + width);
    }
    await page.setViewportSize({ width: 1280, height: 900 });
    // Two services can expose the same native name. Their visible links must stay distinct.
    assert.deepEqual(await links.allInnerTexts(), ["alpha / DefaultQuartzScheduler", "beta / DefaultQuartzScheduler"]);
    assert.doesNotMatch(await page.content(), /sample-(alpha|beta)-guard|never-export-this/);
    await page.getByRole("combobox", { name: "Environment" }).selectOption("Production");
    await page.waitForFunction(() => document.querySelectorAll(".source-link").length === 1);
    assert.match(await page.locator(".source-row").innerText(), /beta/);
    assert.equal(await page.locator(".health-primary small").innerText(), "1 job · 1 trigger");
    await page.getByRole("combobox", { name: "Environment" }).selectOption("");
    await page.waitForFunction(() => document.querySelectorAll(".source-link").length === 2);
    // Keep an independent monitoring circuit on the directory during a command.
    const monitor = await browsers.get(t).newPage();
    await monitor.goto(server + "/quartz-supervisor/");
    const directory = monitor.locator('.app-shell[data-interactive="true"] .source-list[aria-busy="false"]');
    await directory.locator('.status-badge[data-state="Running"]').first().waitFor();
    assert.equal(await directory.locator('.status-badge[data-state="Standby"]').count(), 0);
    await links.first().click();
    await page.locator('.live-label[data-mode="remote"]').waitFor();
    const standby = page.getByRole("button", { name: "Standby", exact: true });
    await standby.click();
    await page.locator('#qs-confirm[open] [value="accept"]').click();
    await page.locator('.page-title [data-state="Standby"]').waitFor();
    await directory.locator('.status-badge[data-state="Standby"]').waitFor({ timeout: 10000 });
    assert.equal(await directory.locator('.status-badge[data-state="Running"]').count(), 1);
    await monitor.close();
    await page.locator("#global-scheduler").selectOption("beta/DefaultQuartzScheduler");
    await page.locator('.page-title [data-state="Running"]').waitFor();
    await page.locator(".access-mode").waitFor();
    assert.equal(await standby.count(), 0);
    await page.locator('.live-label[data-mode="remote"]').waitFor();
    await page.locator(".poster-job").filter({ hasText: "order-sync" }).waitFor();
    await page.getByRole("link", { name: "Jobs", exact: true }).click();
    await page.getByRole("link", { name: "order-sync", exact: true }).first().click();
    await page.locator('[aria-label="Operational state"] .detail-grid').waitFor();
    assert.equal(await page.getByRole("button", { name: "Run now", exact: true }).count(), 0);
    await page.setViewportSize({ width: 390, height: 844 });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await page.locator("#global-scheduler").selectOption("");
    await page.locator('.source-list[aria-busy="false"] .source-link').first().waitFor();
    assert.equal(await page.locator('.source-row [data-state="Standby"].status-badge').count(), 1);
    assert.equal(await page.locator('.source-row [data-state="Running"].status-badge').count(), 1);
    await page.getByRole("button", { name: "Filters", exact: true }).click();
    await page.getByRole("button", { name: "Standby", exact: true }).click();
    await page.locator(".filter-summary").waitFor();
    assert.equal(await page.locator(".source-row").count(), 1);
    await page.getByRole("button", { name: "Reset filters" }).click();
    await page.waitForFunction(() => document.querySelectorAll(".source-row").length === 2);
    await page.getByRole("button", { name: "Filters", exact: true }).click();
    await page.locator("#directory-tools").waitFor({ state: "hidden" });
    await page.evaluate(() => window.scrollTo(0, 0));
    assert.ok(await page.locator(".source-row").first().evaluate(row => row.getBoundingClientRect().bottom <= innerHeight));

});

test("timeline filters, custom UTC dates and narrow list stay in sync with the chart", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, { ASPNETCORE_ENVIRONMENT: "Development" });
    const page = await open(t, server + "/quartz-supervisor/", { viewport: { width: 390, height: 844 } });
    const button = name => page.getByRole("button", { name, exact: true });
    await page.getByRole("link", { name: "Timeline", exact: true }).click();
    await page.locator(".timeline-panel .record-table").waitFor();
    await page.locator("#timeline-search").fill("heartbeat");
    await page.waitForURL(/q=heartbeat/);
    await page.waitForFunction(() => {
        const rows = [...document.querySelectorAll(".timeline-panel tbody tr")];
        return rows.length && rows.every(r => r.innerText.includes("heartbeat"));
    });
    await button("Dates").click();
    await page.locator("#timeline-from").fill("2026-01-03T08:00");
    await page.locator("#timeline-to").fill("2026-01-02T08:00");
    await button("Apply dates").click();
    await page.getByRole("alert").filter({ hasText: "Choose an end" }).waitFor();
    await page.locator("#timeline-to").fill("2026-01-03T08:10");
    await button("Apply dates").click();
    await page.waitForURL(/from=2026-01-03/);
    await page.locator(".timeline-window").filter({ hasText: "08:10:00 UTC" }).waitFor();
    await button("10m").click();
    await button("Chart").click();
    await page.locator(".vis-timeline").waitFor();
    await page.locator(".vis-item").first().waitFor();
    await button("Follow now").click();
    await page.waitForURL(/follow=true/);
    await button("Zoom in").click();
    await page.waitForURL(/follow=false/);
    await page.locator("#timeline-zone").selectOption("local");
    await page.locator(".timeline-window").filter({ hasText: "local" }).waitFor();
    for (let i = 0; i < 3; i++) {
        await button("List").click();
        await page.locator(".timeline-panel .record-table").waitFor();
        await button("Chart").click();
        await page.locator(".vis-timeline").waitFor();
        await page.locator(".vis-item").first().waitFor();
        assert.equal(await page.locator(".vis-timeline").count(), 1);
    }
    await button("List").click();
    await page.locator(".timeline-panel .record-table").waitFor();
    for (const width of [320, 390, 720]) {
        await page.setViewportSize({ width, height: 844 });
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    }
});

test("preparing a failed job never submits a command until confirmed and only follows the new attempt", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, { ASPNETCORE_ENVIRONMENT: "Development" });
    const page = await open(t, server + "/quartz-supervisor/", { viewport: { width: 390, height: 844 } });
    await page.locator('.run-row[data-state="Failed"]').filter({ hasText: "validation-example" }).first().click();
    const prepare = page.getByRole("link", { name: "Prepare a new run" });
    await prepare.waitFor();
    const oldRun = new URL(page.url()).searchParams.get("id");
    assert.ok(oldRun);
    await prepare.click();
    await page.waitForURL(url => url.searchParams.get("prepare") === "true");
    assert.deepEqual([...new URL(page.url()).searchParams.keys()].sort(), ["group", "name", "prepare", "scheduler"]);
    await page.locator(".notice").filter({ hasText: "current job settings" }).waitFor();
    const historyRows = page.locator('[aria-labelledby="job-history-heading"] tbody tr');
    assert.equal(await historyRows.count(), 1);
    const run = page.getByRole("button", { name: "Run now", exact: true });
    await run.click();
    await page.locator("#qs-confirm[open]").filter({ hasText: "Operations" }).waitFor();
    await page.keyboard.press("Escape");
    await page.locator("#qs-confirm").waitFor({ state: "hidden" });
    assert.equal(await page.locator(".manual-run-notice").count(), 0);
    assert.equal(await historyRows.count(), 1);
    await run.click();
    await page.locator("#qs-confirm[open] [value=accept]").click();
    const result = page.locator(".manual-run-notice a.entity-link").filter({ hasText: "Failed" });
    await result.waitFor();
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    await result.click();
    await page.locator('[data-state="Failed"]').first().waitFor();
    assert.notEqual(new URL(page.url()).searchParams.get("id"), oldRun);
    await page.locator(".detail-grid dd").filter({ hasText: "Manual run" }).waitFor();
});

test("an incident opens its scoped job and chart failure filtering survives Back", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, { ASPNETCORE_ENVIRONMENT: "Development", Dashboard__PathBase: "/portal" });
    const page = await open(t, server + "/portal/quartz-supervisor/");
    const summary = page.locator(".incident-list summary");
    await summary.waitFor({ timeout: 20000 });
    await summary.focus();
    await page.keyboard.press("Enter");
    const link = page.locator(".incident-link").first();
    const href = new URL(await link.getAttribute("href"), server);
    assert.equal(href.pathname, "/portal/quartz-supervisor/job");
    assert.equal(href.searchParams.get("scheduler"), "Operations");
    assert.equal(href.searchParams.get("group"), "diagnostics");
    assert.equal(href.searchParams.get("name"), "validation-example");
    await link.click();
    await page.locator('[aria-labelledby="job-history-heading"] tbody tr').first().waitFor();
    await page.goBack();
    await page.locator(".incident-list[open] .incident-link:focus").waitFor();
    await summary.click();
    await page.locator(".trend .filters button").filter({ hasText: "1h" }).click();
    await page.waitForURL(u => u.searchParams.get("period") === "1h");
    await page.locator(".chart-failures").click();
    await page.locator(".chart-filter-label").filter({ hasText: "1h" }).waitFor();
    const failure = page.locator('.run-row[data-state="Failed"]').first();
    await failure.click();
    await page.locator(".detail-grid").first().waitFor();
    await page.goBack();
    await page.locator(".chart-filter-label").filter({ hasText: "1h" }).waitFor();
    assert.equal(new URL(page.url()).searchParams.get("activity"), "chart");
    await page.locator(".run-row:focus").waitFor();
    await page.locator(".activity-filters button").last().click();
    await page.waitForURL(u => u.searchParams.get("activity") === "failed");
    assert.equal(new URL(page.url()).searchParams.get("period"), "1h");
});

test("remote feed loss and browser circuit recovery keep the selected service isolated", { timeout: 75000 }, async t => {
    const { createServer, request: forward } = await import("node:http");
    const api = await start(t, "Samples/Quartz4Api/bin/Release/net11.0/Quartz4Api.dll", { DemoToken: "test-orders", Port: "0" });
    const peer = await start(t, "Samples/Quartz3Api/bin/Release/net11.0/Quartz3Api.dll", { DemoToken: "test-stock", Port: "0" });
    // Terminate only this test fixture's event stream. All other reads still use the real API.
    let stream;
    const relay = createServer((req, res) => {
        const upstream = forward(api + req.url, { headers: { ...req.headers, host: new URL(api).host }, method: req.method }, incoming => {
            if (req.url.endsWith("/events")) stream = res;
            res.writeHead(incoming.statusCode, incoming.headers);
            incoming.on("error", () => res.destroy());
            incoming.pipe(res);
        });
        res.on("close", () => upstream.destroy());
        upstream.on("error", () => res.destroy());
        req.pipe(upstream);
    });
    relay.listen(0, "127.0.0.1");
    await once(relay, "listening");
    t.after(() => { relay.closeAllConnections(); relay.close(); });
    const viewer = await start(t, "Samples/Standalone/bin/Release/net11.0/QuartzSupervisor.Standalone.dll", {
        Port: "0", Apis__orders__Url: "http://127.0.0.1:" + relay.address().port + "/quartz-api",
        Apis__orders__Token: "test-orders", Apis__orders__ReadOnly: "true",
        Apis__stock__Url: peer + "/quartz-api", Apis__stock__Token: "test-stock"
    });
    const browser = await engine.launch();
    t.after(() => browser.close());
    const page = await browser.newPage();
    page.setDefaultTimeout(20000);
    let socket, connections = 0;
    await page.routeWebSocket(/\/_blazor\?/, ws => {
        const peer = ws.connectToServer();
        connections++;
        socket = { ws, peer };
    });
    await page.goto(viewer + "/quartz-supervisor/");
    await page.locator('.app-shell[data-interactive="true"] .source-link').filter({ hasText: "orders" }).click();
    const live = page.locator('.live-label[data-mode="remote"]');
    await live.waitFor();
    assert.ok(stream);
    stream.destroy();
    await page.locator('.live-label[data-mode="snapshot"]').waitFor();
    await live.waitFor();
    const before = connections;
    assert.ok(socket);
    await Promise.all([socket.ws.close({ code: 4000 }), socket.peer.close({ code: 4000 })]);
    const limit = Date.now() + 15000;
    while (connections === before && Date.now() < limit) await new Promise(resolve => setTimeout(resolve, 100));
    assert.ok(connections > before, "the browser opens a new socket");
    await page.locator("#components-reconnect-modal").waitFor({ state: "hidden" });
    await page.locator(".theme-toggle").click();
    await page.locator('[data-theme="dark"]').waitFor({ state: "attached" });
    await live.waitFor();
    assert.equal(new URL(page.url()).searchParams.get("scheduler"), "orders/DefaultQuartzScheduler");
    assert.equal(await page.getByRole("button", { name: "Standby", exact: true }).count(), 0);
    const runs = await page.locator(".run-row").evaluateAll(rows => rows.map(row => row.href));
    assert.equal(runs.length, new Set(runs).size);
    assert.doesNotMatch(await page.content(), /test-orders|test-stock/);
});

test("schedule review preserves UTC bounds across daylight saving changes", { timeout: 60000 }, async t => {
    const server = await start(t, embedded, { ASPNETCORE_ENVIRONMENT: "Development" });
    const root = server + "/quartz-supervisor/";
    const page = await open(t, root, { viewport: { width: 375, height: 667 } });
    const year = new Date().getUTCFullYear() + 1;
    for (const [month, direction] of [[3, "forward"], [10, "back"]]) {
        const last = new Date(Date.UTC(year, month, 0));
        last.setUTCDate(last.getUTCDate() - last.getUTCDay());
        const day = offset => new Date(+last + offset * 86400000).toISOString().slice(0, 10);
        await page.goto(root + "trigger?create=true&jobGroup=reports&jobName=daily-summary");
        await page.locator('.app-shell[data-interactive="true"]').waitFor();
        await page.locator("#trigger-name").fill("dst-preview");
        await page.locator("#trigger-zone").fill("Europe/Luxembourg");
        await page.locator("#trigger-zone").blur();
        await page.locator("#trigger-cron").fill("0 30 2 * * ?");
        await page.locator("#trigger-cron").blur();
        await page.locator(".schedule-options-toggle").click();
        await page.locator("#trigger-start").fill(day(-2) + "T00:00");
        await page.locator("#trigger-end").fill(day(12) + "T20:15");
        await page.locator("#trigger-misfire").selectOption("DoNothing");
        await page.getByRole("button", { name: "Preview next 10 and review" }).click();
        await page.locator(".preview-list li strong").first().waitFor();
        const table = await page.locator(".schedule-review table").innerText();
        assert.ok(table.includes(day(-2) + " 00:00:00 UTC"));
        assert.ok(table.includes(day(12) + " 20:15:00 UTC"));
        const review = await page.locator(".schedule-review").innerText();
        assert.ok(review.includes("Clocks move " + direction));
        assert.ok(review.includes("Skip missed starts"));
        if (month === 10) assert.ok(review.includes("Repeated local time"));
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    }
});
