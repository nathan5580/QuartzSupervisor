// All state lives in this page. The simulation has no HTTP client, persistent storage or real scheduler.
(() => {
    "use strict";
    const $ = selector => document.querySelector(selector);
    const all = selector => [...document.querySelectorAll(selector)];
    const { jobs: definitions, labels } = JSON.parse($("#fixtures").content.textContent);
    const languages = ["en", "fr", "de", "lb"];
    const preferred = new URLSearchParams(location.search).get("lang") || navigator.language.split("-")[0];
    let language = languages.includes(preferred) ? preferred : "en";
    const t = (key, value) => (labels[key]?.[languages.indexOf(language) - 1] ?? key).replace("{0}", value ?? "");
    const amount = (key, count) => {
        if (language === "en" && key === "runs" && count === 1) return "run";
        const one = count === 1 || count === 0 && language === "fr";
        return t(language !== "en" && one && labels[key + " one"] ? key + " one" : key);
    };
    const clock = stamp => new Date(stamp).toISOString().slice(11, 19);
    const duration = ms => (Math.max(0, ms) / 1000).toFixed(1).replace(/\.0$/, "") + "s";
    const el = (tag, cls, text) => {
        const node = document.createElement(tag);
        if (cls) node.className = cls;
        if (text !== undefined) node.textContent = text;
        return node;
    };
    function icon(name) {
        const ns = "http://www.w3.org/2000/svg";
        const svg = document.createElementNS(ns, "svg");
        svg.setAttribute("class", "qs-icon");
        svg.setAttribute("aria-hidden", "true");
        const use = document.createElementNS(ns, "use");
        use.setAttribute("href", "#i-" + name);
        svg.append(use);
        return svg;
    }
    function localize() {
        document.documentElement.lang = language;
        document.title = "Quartz Supervisor · " + t("Interactive demo");
        $("#language").value = language;
        $("#project").href = "https://n8.lu" + (["fr", "de"].includes(language) ? "/" + language : "") + "/apps/quartz-supervisor/";
        all("[data-label]").forEach(node => { node.textContent = t(node.dataset.label); });
        all("[data-name]").forEach(node => {
            node.title = t(node.dataset.name);
            node.setAttribute("aria-label", node.title);
        });
    }

    let jobs, history, stopped, status, interval, selected, metric, segment, next, noticeTimer, lastTick;
    const source = () => $("#api").value;
    const included = job => !source() || job.api === source();
    const waiting = job => job.paused || stopped.has(job.api);
    const live = job => history.find(run => run.job === job && run.state === "Running");
    const suspended = () => jobs.filter(included).every(job => stopped.has(job.api));
    const notify = message => {
        $("#status").textContent = t(message);
        clearTimeout(noticeTimer);
        noticeTimer = setTimeout(() => { $("#status").textContent = ""; }, 3000);
    };
    function seed() {
        history = [];
        stopped = new Set();
        lastTick = Date.now();
        jobs = definitions.map((definition, index) => {
            const job = { ...definition, index, paused: false, next: lastTick + definition.after * 1000, sequence: 0 };
            // Use the same cadence for the sample history and future starts.
            for (let i = 1; i <= 1 + Math.ceil(900 / job.every); i++) {
                const start = job.next - i * job.every * 1000;
                const end = start + job.seconds * 1000;
                const result = end > lastTick ? "Running" : job.exampleFailure && i % 4 === 1 ? "Failed" : "Completed";
                history.push({ job, start, end, state: result });
            }
            return job;
        });
        history.sort((a, b) => b.start - a.start);
        $("#api").value = status = "";
        selected = segment = null;
        interval = 300;
        metric = "volume";
        $("#show-jobs").setAttribute("aria-expanded", "false");
        render();
    }

    function start(job, now, manual = false) {
        if (live(job) || stopped.has(job.api)) return;
        const fail = !manual && job.exampleFailure && ++job.sequence % 4 === 0;
        history.unshift({ job, start: now, end: now + job.seconds * 1000, state: "Running", fail });
    }
    function tick() {
        if (document.hidden) return;
        const now = Date.now();
        const delay = now - lastTick;
        lastTick = now;
        for (const run of history) {
            if (run.state === "Running" && run.end <= now) run.state = run.fail ? "Failed" : "Completed";
        }
        for (const job of jobs) {
            if (!waiting(job) && job.next <= now) {
                if (delay < 5000) start(job, now);
                job.next = now + (delay >= 5000 ? job.after : job.every) * 1000;
            }
        }
        history = history.filter(r => now - r.start < 16 * 60 * 1000 || r === selected?.run);
        render();
    }

    function show(job, run) {
        selected = { job, run };
        renderDialog();
        $("#detail").showModal();
    }
    function renderDialog() {
        const { job } = selected;
        const run = selected.run ?? history.find(r => r.job === job);
        const running = live(job);
        $("#detail-title").textContent = job.name;
        $("#description").textContent = [job.api, job.group, t("Every {0} seconds", job.every)].join(" · ");
        const data = [
            [t("Next run"), waiting(job) ? t("Paused") : clock(job.next) + " UTC"],
            [t("Started"), run ? clock(run.start) + " UTC" : "—"],
            [t("Duration"), run ? duration(Math.min(Date.now(), run.end) - run.start) : "—"],
            [t("Result"), run ? t(run.state) : "—"]
        ];
        $("#detail-values").replaceChildren(...data.flatMap(([label, value]) => [el("dt", "", label), el("dd", "", value)]));
        $("#error").hidden = run?.state !== "Failed";
        $("#run").textContent = t(run?.state === "Failed" ? "Retry" : "Run now");
        $("#run").disabled = !!running || stopped.has(job.api);
        $("#pause").textContent = t(job.paused ? "Resume" : "Pause");
        $("#cancel").hidden = !running || !!selected.run && selected.run !== running;
    }

    function updateStandby() {
        const pause = !suspended();
        for (const api of new Set(jobs.filter(included).map(job => job.api))) {
            if (pause) stopped.add(api);
            else stopped.delete(api);
        }
        if (!pause) for (const job of jobs.filter(included)) {
            if (job.next <= Date.now()) job.next = Date.now() + job.after * 1000;
        }
        notify(pause ? "On standby" : "Scheduling resumed");
        render();
    }

    function renderJobs(now) {
        const visible = jobs.filter(included);
        next = visible.filter(job => !waiting(job)).sort((a, b) => a.next - b.next)[0];
        $("#standby").replaceChildren(icon(suspended() ? "play" : "pause"), el("span", "", t(suspended() ? "Start scheduler" : "Standby")));
        $("#clock").textContent = next ? clock(next.next) : "—";
        $("#countdown").textContent = next ? t("In") + " " + Math.max(0, Math.ceil((next.next - now) / 1000)) + "s" : t("Paused");
        $("#next-run span").textContent = next?.name ?? t("All schedules paused");
        $("#next-run").disabled = !next;
        $("#schedule").textContent = next ? next.api + " · " + t("Every {0} seconds", next.every) : t("No runs scheduled");
        $("#job-count").textContent = visible.length + " " + t("jobs");
        $("#show-jobs span").textContent = t($("#show-jobs").getAttribute("aria-expanded") === "true" ? "Hide jobs" : "Show jobs");
        for (const job of jobs) {
            let row = $("#job-" + job.index);
            if (!row) {
                row = el("button", "signal-row");
                row.id = "job-" + job.index;
                const mark = el("span", "signal-icon tone-" + (job.index % 4));
                mark.append(icon("calendar"));
                const identity = el("span", "row-title");
                identity.append(el("strong", "", job.name), el("small"));
                const timer = el("span", "row-time");
                timer.append(el("strong"), el("small"));
                row.append(mark, identity, timer);
                row.addEventListener("click", () => show(job));
                $("#job-list").append(row);
            }
            row.hidden = !included(job);
            row.querySelector(".row-title small").textContent = job.api + " · " + job.group;
            row.querySelector(".row-time strong").textContent = waiting(job) ? t("Paused") : clock(job.next);
            row.querySelector(".row-time small").textContent = live(job) ? t("Running") : t("Every {0} seconds", job.every);
        }
    }

    function stats(rows) {
        const totals = { Running: 0, Failed: 0, Completed: 0, Cancelled: 0 };
        const durations = [];
        for (const r of rows) {
            totals[r.state]++;
            if (r.state === "Completed" || r.state === "Failed") durations.push(r.end - r.start);
        }
        durations.sort((a, b) => a - b);
        return { ...totals, p95: durations[Math.ceil(durations.length * .95) - 1] ?? 0 };
    }

    function renderChart(rows, now) {
        const plot = $(".trend-plot");
        const metrics = stats(rows);
        $("#volume strong").textContent = rows.length;
        $("#latency strong").textContent = metrics.p95 ? duration(metrics.p95) : "—";
        for (const key of ["volume", "latency"]) $("#" + key).setAttribute("aria-pressed", String(metric === key));
        for (const [state, cls] of [["Completed", "succeeded"], ["Failed", "unsuccessful"], ["Running", "in-flight"]]) {
            const count = metrics[state];
            const key = state.toLowerCase();
            $(".trend-legend ." + cls).textContent = count + " " + amount(key, count);
        }
        const count = Math.max(6, Math.min(30, Math.floor(plot.clientWidth / 25)));
        const span = (interval * 1000) / count;
        const from = now - interval * 1000;
        const buckets = Array.from({ length: count }, () => []);
        rows.forEach(r => buckets[Math.min(count - 1, Math.max(0, Math.floor((r.start - from) / span)))].push(r));
        const values = buckets.map(stats);
        const max = Math.max(1, ...values.map((v, i) => metric === "volume" ? buckets[i].length : v.p95));
        while (plot.children.length > count) plot.lastElementChild.remove();
        for (let i = 0; i < count; i++) {
            const start = from + span * i, end = start + span;
            let bar = plot.children[i];
            if (!bar) {
                bar = el("button", "trend-slot");
                bar.append(el("span", "stack"), el("span", "chart-tip"));
                bar.addEventListener("click", () => {
                    segment = bar.range;
                    status = "";
                    render();
                });
                plot.append(bar);
            }
            bar.range = [start, end];
            bar.dataset.position = i < count / 3 ? "start" : i >= count * 2 / 3 ? "end" : "center";
            const v = values[i];
            const tip = clock(start) + " – " + clock(end) + " UTC · " + buckets[i].length + " " + amount("runs", buckets[i].length) + " · " +
                v.Failed + " " + amount("failed", v.Failed) + " · p95 " + (v.p95 ? duration(v.p95) : "—");
            bar.setAttribute("aria-label", tip);
            bar.lastElementChild.textContent = tip;
            bar.disabled = !buckets[i].length;
            const parts = metric === "volume" ? [["succeeded", v.Completed], ["unsuccessful", v.Failed], ["other-results", v.Cancelled], ["in-flight", v.Running]] : [["latency", v.p95]];
            const stack = bar.firstElementChild;
            while (stack.children.length > parts.length) stack.lastElementChild.remove();
            parts.forEach(([cls, n], k) => {
                let part = stack.children[k];
                if (!part) { part = el("span"); stack.append(part); }
                part.className = cls;
                part.style.height = (n / max * 100).toFixed(2) + "%";
                part.style.minHeight = n === 0 ? "" : "2px";
            });
        }
        all(".trend-axis span").forEach((label, i) => {
            label.textContent = clock(from + (now - from) * i / 2) + (i === 2 ? " UTC" : "");
        });
    }

    const symbol = { Completed: "check", Running: "pulse", Failed: "error", Cancelled: "pause" };
    function renderActivity(rows, now) {
        const scope = segment ? rows.filter(r => r.start >= segment[0] && r.start < segment[1]) : rows;
        const totals = stats(scope);
        for (const button of all("[data-status]")) {
            const key = button.dataset.status;
            button.setAttribute("aria-pressed", String(key === status));
            if (key) button.querySelector("b").textContent = totals[key];
        }
        $('[data-status="Failed"] b').classList.toggle("failed-count", totals.Failed > 0);
        $("#clear").hidden = !segment;
        if (segment) $("#clear span").textContent = clock(segment[0]) + " – " + clock(segment[1]);
        const list = $(".run-list");
        const visible = scope.filter(r => !status || r.state === status).slice(0, 8);
        $("#no-results").hidden = visible.length > 0;
        // Retain a focused execution when newer runs arrive.
        const pinned = document.activeElement?.closest(".run-row")?.run;
        if (pinned && scope.includes(pinned) && !visible.includes(pinned)) visible.push(pinned);
        const wanted = new Set(visible);
        for (const button of [...list.children]) if (!wanted.has(button.run)) button.remove();
        visible.forEach((r, i) => {
            let item = [...list.children].find(button => button.run === r);
            if (!item) {
                item = el("button", "run-row");
                item.run = r;
                const title = el("span", "row-title");
                title.append(el("strong", "", r.job.name), el("small", "", r.job.api + " · " + r.job.group));
                item.append(el("span", "run-symbol"), title, el("span", "run-state"), el("span", "run-duration"), el("time", "run-time", clock(r.start) + " UTC"), icon("next"));
                item.addEventListener("click", () => show(r.job, r));
                list.insertBefore(item, list.children[i] ?? null);
            }
            if (item.dataset.state !== r.state) {
                item.dataset.state = r.state;
                item.querySelector(".run-symbol").replaceChildren(icon(symbol[r.state]));
            }
            item.querySelector(".run-state").textContent = t(r.state);
            const time = item.querySelector(".run-duration");
            if (r.state === "Running") {
                const percent = Math.min(99, Math.max(0, Math.floor(100 * (now - r.start) / (r.end - r.start))));
                const meter = el("span", "capacity");
                const fill = el("span");
                fill.style.width = percent + "%";
                meter.append(fill);
                time.replaceChildren(meter, el("span", "", percent + "%"));
            } else time.textContent = duration(r.end - r.start);
        });
    }

    function render() {
        const now = Date.now();
        $(".overview-board").hidden = false;
        all("[data-window]").forEach(b => b.setAttribute("aria-pressed", String(Number(b.dataset.window) === interval)));
        const rows = history.filter(r => included(r.job) && r.start >= now - interval * 1000);
        renderJobs(now);
        renderChart(rows, now);
        // Keep a selected absolute time range stable while the live window moves.
        renderActivity(segment ? history.filter(r => included(r.job)) : rows, now);
        if (selected && $("#detail").open) renderDialog();
    }

    $("#language").addEventListener("change", event => {
        language = event.target.value;
        localize();
        render();
    });
    $("#api").addEventListener("change", () => { status = ""; segment = null; render(); });
    $("#next-run").addEventListener("click", () => { if (next) show(next); });
    $("#show-jobs").addEventListener("click", event => {
        const button = event.currentTarget;
        button.setAttribute("aria-expanded", String(button.getAttribute("aria-expanded") !== "true"));
        render();
    });
    $("#reset").addEventListener("click", () => {
        $("#job-list").replaceChildren();
        seed();
        notify("Demo reset");
    });
    $("#detail").addEventListener("close", () => { selected = null; });
    $("#run").addEventListener("click", () => {
        if (!selected || live(selected.job) || stopped.has(selected.job.api)) return;
        start(selected.job, Date.now(), true);
        $("#detail").close();
        segment = null;
        status = "";
        notify("Simulated run started");
        render();
    });
    $("#cancel").addEventListener("click", () => {
        if (!selected) return;
        const run = live(selected.job);
        if (!run || selected.run && run !== selected.run) return;
        run.end = Date.now();
        run.state = "Cancelled";
        $("#detail").close();
        status = "";
        segment = null;
        notify("Execution stopped");
        render();
    });
    $("#pause").addEventListener("click", () => {
        if (!selected) return;
        const job = selected.job;
        job.paused = !job.paused;
        if (!job.paused && job.next < Date.now()) job.next = Date.now() + job.after * 1000;
        render();
    });
    $("#standby").addEventListener("click", () => {
        if (suspended()) updateStandby();
        else {
            $("#confirm").returnValue = "";
            $("#confirm").showModal();
        }
    });
    $("#confirm").addEventListener("close", event => {
        if (event.target.returnValue === "accept") updateStandby();
    });
    for (const key of ["volume", "latency"]) $("#" + key).addEventListener("click", () => { metric = key; render(); });
    all("[data-window]").forEach(button => button.addEventListener("click", () => {
        interval = Number(button.dataset.window);
        segment = null;
        render();
    }));
    all("[data-status]").forEach(button => button.addEventListener("click", () => { status = button.dataset.status; render(); }));
    $("#clear").addEventListener("click", () => { segment = null; render(); });
    localize();
    seed();
    document.addEventListener("visibilitychange", tick);
    window.addEventListener("resize", render);
    window.setInterval(tick, 1000);
})();
