(() => {
  // Keep the focus trap, Escape key and focus restoration of a native dialog.
  // Never reuse a previous returnValue when Escape dismisses a second prompt.
  let confirmation;
  window.quartzSupervisorConfirm = async (title, detail, action, destructive) => {
    const modal = document.getElementById("qs-confirm");
    if (!modal || document.querySelector("dialog[open]")) return false;
    const here = location.href;
    // close() clears the open flag synchronously, but delivers the close event
    // later. Finish the previous decision before reusing this dialog.
    if (confirmation) {
      await confirmation;
      if (location.href !== here || !modal.isConnected || document.querySelector("dialog[open]")) return false;
    }
    const button = modal.querySelector('[value="accept"]');
    modal.returnValue = "";
    modal.querySelector("#confirm-title").textContent = title;
    modal.querySelector("#confirm-detail").textContent = detail;
    button.textContent = action;
    button.className = destructive ? "button-danger" : "button-primary";
    modal.showModal();
    confirmation = new Promise(resolve => {
      const cancel = () => modal.close("cancel");
      const timeout = setTimeout(cancel, 55000);
      window.addEventListener("popstate", cancel);
      modal.addEventListener("close", () => {
        clearTimeout(timeout);
        window.removeEventListener("popstate", cancel);
        confirmation = undefined;
        resolve(location.href === here && modal.returnValue === "accept");
      }, { once: true });
    });
    return confirmation;
  };

  const finder = () => document.getElementById("qs-finder");
  function open() {
    const dialog = finder();
    if (!dialog || dialog.open || document.querySelector("dialog[open]")) return;
    dialog.showModal();
    const input = dialog.querySelector("input");
    input.focus();
    input.select();
  }

  document.addEventListener("click", event => {
    if (event.target.closest("#open-finder")) open();
    const dialog = finder();
    if (!dialog?.open) return;
    if (event.target.closest(".finder-list a")) dialog.close();
    if (event.target === dialog) {
      const r = dialog.getBoundingClientRect();
      if (event.clientX < r.left || event.clientX > r.right || event.clientY < r.top || event.clientY > r.bottom) dialog.close();
    }
  });

  document.addEventListener("keydown", event => {
    if ((event.ctrlKey || event.metaKey) && !event.altKey && event.key.toLowerCase() === "k") {
      event.preventDefault();
      open();
      return;
    }
    const dialog = finder();
    if (!dialog?.open || event.isComposing) return;
    const input = dialog.querySelector("input");
    // A native search input otherwise consumes the first Escape to clear its text.
    if (event.key === "Escape") {
      event.preventDefault();
      dialog.close();
      return;
    }
    const links = [...dialog.querySelectorAll(".finder-list a")];
    if (event.key === "Enter" && event.target === input && !dialog.querySelector("[data-pending]")) {
      event.preventDefault();
      links[0]?.click();
    }
    if (event.key === "ArrowDown" || event.key === "ArrowUp") {
      event.preventDefault();
      const next = links.indexOf(event.target) + (event.key === "ArrowDown" ? 1 : -1);
      (links[next] ?? input).focus();
    }
  });

  // Use the server's capture time for the countdown, even if the operator's clock is skewed.
  let previousCapture;
  let receivedAt;
  function tick() {
    if (document.hidden) return;
    const countdown = document.querySelector("[data-next-fire]");
    if (!countdown) return;
    const capture = Number(countdown.dataset.captured);
    if (capture !== previousCapture) {
      previousCapture = capture;
      receivedAt = performance.now();
    }
    const seconds = Math.ceil((Number(countdown.dataset.nextFire) - capture - performance.now() + receivedAt) / 1000);
    const prefix = (countdown.dataset.in || "In") + " ";
    const text = seconds <= 0 ? (countdown.dataset.due || "Due") : seconds < 60 ? prefix + seconds + "s" :
      seconds < 3600 ? prefix + Math.floor(seconds / 60) + "m " + seconds % 60 + "s" :
      seconds < 86400 ? prefix + Math.floor(seconds / 3600) + "h " + Math.floor(seconds % 3600 / 60) + "m" :
      prefix + Math.floor(seconds / 86400) + "d";
    if (countdown.textContent !== text) countdown.textContent = text;
  }
  window.setInterval(tick, 1000);
  document.addEventListener("visibilitychange", tick);
})();

window.quartzSupervisorExport = data => {
  const blob = new Blob([JSON.stringify(data, null, 2)], { type: "application/json" });
  const a = document.createElement("a");
  a.href = URL.createObjectURL(blob);
  a.download = "quartz-events-" + new Date().toISOString().slice(0, 10) + ".json";
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 5000);
};

(() => {
  function place(menu) {
    const trigger = menu.previousElementSibling;
    if (!trigger?.isConnected) return;
    const rect = trigger.getBoundingClientRect();
    const below = rect.bottom + menu.offsetHeight + 10 < innerHeight;
    menu.style.top = Math.max(8, below ? rect.bottom + 5 : rect.top - menu.offsetHeight - 5) + "px";
    menu.style.left = Math.max(8, Math.min(innerWidth - menu.offsetWidth - 8, rect.right - menu.offsetWidth)) + "px";
  }
  document.addEventListener("toggle", event => {
    if (event.newState === "open" && event.target.matches(".row-popover")) place(event.target);
  }, true);
  document.addEventListener("click", event => {
    const menu = event.target.closest(".row-popover");
    if (menu && event.target.closest("a, button")) menu.hidePopover();
  });
  const reposition = () => document.querySelectorAll(".row-popover:popover-open").forEach(place);
  window.addEventListener("resize", reposition);
  document.addEventListener("scroll", reposition, true);
})();

window.quartzSupervisorWatchChart = (plot, component) => {
  if (!plot?.isConnected || !window.ResizeObserver) return;
  // A minimum 24px hit area plus a pixel for subpixel rounding.
  let previous;
  const observer = new ResizeObserver(([entry]) => {
    if (!plot.isConnected) { observer.disconnect(); return; }
    const width = entry.contentRect.width;
    const capacity = Math.max(1, Math.min(49, Math.floor(width / 25)));
    if (!width || capacity === previous) return;
    previous = capacity;
    component.invokeMethodAsync("SetCapacity", capacity).catch(() => {
      // Navigation can dispose the circuit between measurement and delivery.
      if (!plot.isConnected) observer.disconnect();
      previous = undefined;
    });
  });
  observer.observe(plot);
};

window.quartzSupervisorFocusRuns = () => {
  const title = document.getElementById("run-history");
  title?.focus({ preventScroll: true });
  title?.scrollIntoView({ block: "start" });
};

window.quartzSupervisorFavorites = {
  read(key) {
    try {
      const raw = localStorage.getItem(key);
      if (!raw || raw.length > 200000) return [];
      const list = JSON.parse(raw);
      return Array.isArray(list) ? list.filter(x => x && x.kind === "job" &&
        [x.scheduler, x.group, x.name].every(v => typeof v === "string")).slice(0, 30) : [];
    } catch { return []; }
  },
  write(key, entries) {
    try { localStorage.setItem(key, JSON.stringify(entries)); }
    catch { /* The circuit still holds the favorites when storage is disabled. */ }
  }
};
