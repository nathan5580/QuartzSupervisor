"""Assemble the isolated static playground from the dashboard's styles, icons and translations."""
from html import escape
import json
from pathlib import Path
import re
from shutil import copyfile
from hashlib import sha256

root = Path(__file__).resolve().parents[1]
src = root / "Samples/Browser"
library = root / "Libraries/QuartzSupervisor.Dashboard"
assets = library / "wwwroot"
out = root / "artifacts/playground"
(out / "fonts").mkdir(parents=True, exist_ok=True)

page = (src / "index.html").read_text()
script = (src / "playground.js").read_text()
data = json.loads((src / "fixtures.json").read_text())
catalog = json.loads((library / "Services/Translations.json").read_text())
keys = set(re.findall(r'data-(?:label|name)="([^"]+)"', page))
keys.update(re.findall(r'\bt\("([^"]+)"', script))
keys.update(("runs", "runs one", "Running", "Completed", "Failed", "Cancelled", "completed", "failed", "running", "completed one",
             "failed one", "Resume", "Pause", "Retry", "Run now", "Start scheduler", "Standby", "On standby"))
for key in sorted(keys):
    if key not in data["labels"]:
        data["labels"][key] = catalog[key]
assert all(len(value) == 3 for value in data["labels"].values())
page = page.replace("<!--fixtures-->", escape(json.dumps(data, ensure_ascii=False, separators=(",", ":")), quote=False))

icons = (library / "DashboardIcon.razor").read_text()
paths = dict(re.findall(r'case "([^"]+)":\s*(.*?)\s*break;', icons, re.S))
wanted = {"play", "pause", "pulse", "check", "error", "calendar", "next", "refresh", "time", "close"}
sprite = ['<svg width="0" height="0" style="position:absolute" aria-hidden="true" focusable="false">']
for key in sorted(wanted):
    sprite.append(f'<symbol id="i-{key}" viewBox="0 0 24 24" fill="none" stroke="currentColor" '
                  f'stroke-width="2" stroke-linecap="round" stroke-linejoin="round">{paths[key]}</symbol>')
sprite.append("</svg>")
page = page.replace("<!--icons-->", "".join(sprite))

css = "\n".join(path.read_text() for path in [
    assets / "dashboard.css", assets / "dashboard-overview.css",
    assets / "dashboard-insights.css", assets / "dashboard-display.css", src / "playground.css"
])
for name, contents in [("playground.css", css), ("playground.js", script)]:
    (out / name).write_text(contents)
    digest = sha256(contents.encode()).hexdigest()[:12]
    page = page.replace(f'"./{name}"', f'"./{name}?v={digest}"')
for path in sorted((assets / "fonts").iterdir()):
    if path.suffix in (".woff2", ".txt"):
        copyfile(path, out / "fonts" / path.name)
copyfile(assets / "quartz-mark.svg", out / "quartz-mark.svg")
copyfile(root / "LICENSE", out / "LICENSE.txt")
(out / "index.html").write_text(page)
print("Static demo ready in artifacts/playground/")
