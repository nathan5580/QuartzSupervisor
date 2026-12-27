import assert from "node:assert/strict";
import { test } from "node:test";
import { chromium, webkit } from "playwright";

const url = new URL("../../artifacts/playground/index.html?lang=fr", import.meta.url);

for (const engine of [chromium, webkit]) {
    test("offline playground in " + engine.name() + " keeps controls in this tab", { timeout: 60000 }, async t => {
        const browser = await engine.launch();
        t.after(() => browser.close());
        const page = await browser.newPage({ viewport: { width: 1366, height: 768 }, offline: engine === chromium });
        page.setDefaultTimeout(7500);
        const errors = [];
        page.on("pageerror", e => errors.push(e.message));
        page.on("console", e => { if (e.type() === "error") errors.push(e.text()); });
        page.on("request", r => { if (!r.url().startsWith("file:")) errors.push("external request " + r.url()); });
        page.on("websocket", ws => errors.push(ws.url()));
        // WebKit's offline emulation also rejects file:// navigations. Block network
        // access during its initial file load and emulate disconnection afterwards.
        await page.route(/^https?:/, route => route.abort());
        await page.goto(url.href);
        await page.locator(".run-row").first().waitFor();
        await page.evaluate(() => document.fonts.ready);
        await page.context().setOffline(true);
        assert.equal(await page.locator("html").getAttribute("lang"), "fr");
        assert.equal(await page.locator("#demo-label").innerText(), "Simulation");
        assert.ok((await page.locator("#api").boundingBox()).height >= 36);
        assert.equal(await page.locator(".signal-row:visible").count(), 6);
        await page.locator('#api').selectOption("orders");
        assert.equal(await page.locator(".signal-row:visible").count(), 3);
        await page.locator('[data-status="Failed"]').click();
        await page.locator(".run-row").first().click();
        await page.locator("#error").waitFor();
        assert.equal(await page.locator("#run").innerText(), "Réessayer");
        await page.locator("#run").click();
        await page.locator('.run-row[data-state="Running"]').filter({ hasText: "send-invoices" }).first().waitFor();
        await page.locator("#standby").click();
        await page.locator("#confirm [value=accept]").click();
        await page.locator("#standby").filter({ hasText: "Démarrer" }).waitFor();
        await page.locator("#api").selectOption("stock");
        assert.equal(await page.locator("#standby").innerText(), "Mettre en veille");
        await page.locator("#latency").click();
        assert.equal(await page.locator("#latency").getAttribute("aria-pressed"), "true");
        await page.locator('.trend-slot:enabled').last().click();
        await page.locator("#clear").click();
        for (const language of ["en", "lb", "de", "fr"]) {
            await page.locator("#language").selectOption(language);
            assert.equal(await page.locator("html").getAttribute("lang"), language);
            for (const width of [320, 390, 768, 1024, 1366]) {
                await page.setViewportSize({ width, height: 844 });
                assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), language + " " + width);
                if (width >= 375) {
                    const row = await page.locator(".run-row").first().boundingBox();
                    assert.ok(row.y + row.height <= 844, "first run at " + language + " " + width);
                }
            }
        }
        await page.setViewportSize({ width: 390, height: 844 });
        await page.locator("#show-jobs").click();
        await page.locator(".signal-row:visible").first().click();
        await page.locator("#pause").click();
        assert.equal(await page.locator("#pause").innerText(), "Reprendre");
        await page.keyboard.press("Escape");
        await page.locator("#reset").click();
        assert.equal(await page.locator("#api").inputValue(), "");
        assert.equal(await page.locator('.signal-row:visible').count(), 0);
        assert.equal(await page.locator(".run-list").evaluate(el => el.getBoundingClientRect().top < innerHeight), true);
        assert.deepEqual(errors, []);
    });
}
