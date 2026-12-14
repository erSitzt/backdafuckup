"""Takes the README's and the manual's pictures from a running demo instance (tests/Backdafuckup.Demo).

Run by scripts/screenshots.sh inside the Playwright image:
    python3 shoot.py <base-url> <out-dir> [name ...]
Without names it takes every picture in SHOTS.

Pictures are saved with a palette of 256 colours (about a third of the size; the console's flat colours do not
suffer), because the server builds them in. Every picture is checked before it is saved: the page's text must not contain an IPv4 address outside the documentation
ranges (RFC 5737) or loopback, so that nothing but demo data ends up in the repository.
"""

import asyncio
import io
import ipaddress
import re
import sys

from PIL import Image
from playwright.async_api import async_playwright

USER = "admin"
PASSWORD = "demo-password-1"
VIEWPORT = {"width": 1440, "height": 900}

DOCUMENTATION_NETWORKS = [ipaddress.ip_network(n) for n in ("192.0.2.0/24", "198.51.100.0/24", "203.0.113.0/24", "127.0.0.0/8")]


async def settle(page, ms=1500, ready="h1"):
    """Waits until the console has rendered the page and loaded its data, then a moment for charts to draw.

    The console is a WebAssembly app: after the browser's load event it still starts up, renders the page title (h1)
    and fetches its data, showing a progress bar meanwhile. The page counts as loaded when no progress bar has been
    visible for a second."""
    await page.wait_for_selector(ready, timeout=60000)
    quiet = 0
    for _ in range(120):
        busy = await page.locator(".mud-progress-linear:visible, .mud-skeleton:visible").count()
        quiet = 0 if busy else quiet + 1
        if quiet >= 4:
            break
        await page.wait_for_timeout(250)
    await page.wait_for_timeout(ms)


async def open_help(page):
    await page.get_by_label("Help for this page").click()
    await page.mouse.move(700, 880)
    await page.wait_for_timeout(1500)


async def next_step(page):
    await page.get_by_role("button", name="Next").click()
    await settle(page, 1000)


async def restore_menu(page):
    row = page.locator("tr", has_text="sql-01").first
    await row.get_by_role("button", name="Restore").click()
    await page.wait_for_timeout(800)


async def api(page, path):
    """GETs from the API as the signed-in user (to find the ids of the demo's objects)."""
    return await page.evaluate("async path => (await fetch(path)).json()", path)


async def latest_session(page, name):
    sessions = await api(page, "/api/sessions?limit=200")
    return "/sessions/" + next(s["id"] for s in sessions if s["name"] == name)


async def job(page, name):
    jobs = await api(page, "/api/jobs")
    return "/jobs/" + next(j["id"] for j in jobs if j["name"] == name)


async def database(page, vm, name):
    databases = await api(page, "/api/sql/databases")
    return "/sql/databases/" + next(d["id"] for d in databases if d["vmName"] == vm and d["name"] == name)


async def newest_point(page, vm):
    vms = await api(page, "/api/restore-points/vms?q=" + vm)
    rows = vms["items"] if isinstance(vms, dict) else vms
    row = next(r for r in rows if r.get("vmName", r.get("name")) == vm)
    return "/restore/" + row["latest"]["id"]


# The demo's Hyper-V failover cluster, as Virtualization and Inventory title its panel.
HYPERV = "hv-cluster-01"


def panel(page, title):
    """The expansion panel of a pool, vCenter or Hyper-V connection, by the title in its header."""
    return page.locator(".mud-expand-panel", has=page.locator(".mud-expand-panel-header", has_text=title)).first


async def toggle_hyperv(page):
    """Opens the Hyper-V cluster's panel (Virtualization), or closes it (Inventory, where every panel starts open)."""
    await panel(page, HYPERV).locator(".mud-expand-panel-header").click()
    await page.mouse.move(700, 880)
    await page.wait_for_timeout(1000)


async def install_host_agents(page):
    """The Hyper-V cluster's panel with Install host agents open and the hosts' Windows administrator chosen."""
    await toggle_hyperv(page)
    hyperv = panel(page, HYPERV)
    await hyperv.get_by_role("button", name="Install host agents").click()
    await page.wait_for_timeout(800)
    await hyperv.locator(".mud-select").first.click()
    await page.wait_for_timeout(500)
    await page.locator(".mud-popover-open .mud-list-item", has_text="svc-hyperv").first.click()
    await page.mouse.move(700, 880)
    await page.wait_for_timeout(1000)


async def hyperv_volumes(page):
    """The restore wizard at Target with the volumes a disk can go to open: the cluster shared volume and the nodes' own."""
    await next_step(page)
    await page.locator(".mud-select", has_text="pdm-app-01-data1.vhdx").first.click()
    await page.mouse.move(700, 880)
    await page.wait_for_timeout(1000)


async def hyperv_hosts(page):
    """The Hyper-V cluster's nodes in the Inventory: cluster, Windows version and host agent."""
    await panel(page, HYPERV).get_by_role("tab", name=re.compile(r"^Hosts")).click()
    await page.wait_for_timeout(1000)


# name: file name in docs/manual/images (without .png).
# path: console address, or an async function of the page that returns it.
# before: what to do on the page before the picture; wait: extra milliseconds after the data has loaded;
# ready: what marks the page as rendered (default: its title); height: a taller window for a long page.
SHOTS = [
    {"name": "home", "path": "/"},
    {"name": "job-editor", "path": lambda page: job(page, "Business applications"), "before": next_step},
    {"name": "backups", "path": "/backups"},
    {"name": "history", "path": "/sessions"},
    {"name": "session", "path": lambda page: latest_session(page, "SQL Server"), "height": 1180},
    {"name": "session-vsphere", "path": lambda page: latest_session(page, "vSphere servers"), "height": 1180},
    {"name": "jobs", "path": "/jobs"},
    {"name": "tape", "path": "/infrastructure/tape"},
    {"name": "restore-menu", "path": "/backups?q=sql", "before": restore_menu},
    {"name": "restore-wizard", "path": lambda page: newest_point(page, "erp-app-01"), "before": next_step},
    {"name": "sql-databases", "path": "/sql/databases"},
    {"name": "sql-database", "path": lambda page: database(page, "sql-01", "ERP")},
    {"name": "inventory", "path": "/inventory", "before": toggle_hyperv},
    {"name": "hyperv-cluster", "path": "/infrastructure/pools", "before": install_host_agents},
    {"name": "hyperv-inventory", "path": "/inventory"},
    {"name": "hyperv-nodes", "path": "/inventory", "before": hyperv_hosts},
    {"name": "hyperv-session", "path": lambda page: latest_session(page, "Hyper-V servers"), "height": 1180},
    {"name": "hyperv-restore", "path": lambda page: newest_point(page, "pdm-app-01"), "before": hyperv_volumes},
    {"name": "repositories", "path": "/infrastructure/repositories"},
    {"name": "users", "path": "/administration/users"},
    {"name": "help-drawer", "path": "/backups", "before": open_help},
    {"name": "wall", "path": "/wall", "ready": "a[href=\"/\"]:has-text(\"Back to Home\")"},
]


def check_addresses(text, name):
    for match in re.findall(r"\b(?:\d{1,3}\.){3}\d{1,3}\b", text):
        try:
            address = ipaddress.ip_address(match)
        except ValueError:
            continue
        if not any(address in network for network in DOCUMENTATION_NETWORKS):
            raise SystemExit(f"{name}: the page shows {match}, which is not a documentation address; picture not saved.")


async def main():
    base, out = sys.argv[1].rstrip("/"), sys.argv[2]
    wanted = set(sys.argv[3:])
    shots = [s for s in SHOTS if not wanted or s["name"] in wanted]
    unknown = wanted - {s["name"] for s in SHOTS}
    if unknown:
        raise SystemExit(f"Unknown pictures: {', '.join(sorted(unknown))}")

    async with async_playwright() as p:
        browser = await p.chromium.launch()
        context = await browser.new_context(viewport=VIEWPORT, device_scale_factor=1, locale="en-US", timezone_id="Europe/Berlin")
        page = await context.new_page()
        page.on("console", lambda m: print(f"  console {m.type}: {m.text[:200]}") if m.type == "error" else None)
        await page.goto(base + "/", wait_until="load")
        status = await page.evaluate(
            """async ([user, password]) => (await fetch('/api/auth/login', {method: 'POST',
                headers: {'Content-Type': 'application/json', 'X-BDFU-Request': '1'},
                body: JSON.stringify({userName: user, password})})).status""",
            [USER, PASSWORD])
        if status != 204:
            raise SystemExit(f"Sign-in failed: HTTP {status}")

        for shot in shots:
            await page.set_viewport_size({"width": VIEWPORT["width"], "height": shot.get("height", VIEWPORT["height"])})
            path = shot["path"] if isinstance(shot["path"], str) else await shot["path"](page)
            print(f"{shot['name']}: {path}")
            await page.goto(base + path, wait_until="load")
            await settle(page, shot.get("wait", 1500), shot.get("ready", "h1"))
            if "before" in shot:
                await shot["before"](page)
            check_addresses(await page.inner_text("body"), shot["name"])
            png = await page.screenshot(full_page=False)
            palette = Image.open(io.BytesIO(png)).convert("RGB").quantize(colors=256, method=Image.Quantize.MEDIANCUT, dither=Image.Dither.NONE)
            palette.save(f"{out}/{shot['name']}.png", optimize=True)
        await browser.close()


asyncio.run(main())
