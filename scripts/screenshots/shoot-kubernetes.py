"""Takes the manual's Kubernetes pictures from a test installation that has a kind cluster with the demo workloads.

The demo instance has no real cluster (its mover would need a registry), so these pictures come from a real one:
1. Create a kind cluster, connect it to a test installation as "k8s-shop" through the agent, apply kind-demo.yaml and put
   some data in (orders in PostgreSQL, keys in Redis, files in uploads).
2. Back its namespaces up with a job "Kubernetes apps" (twice); then delete the Service web in shop and scale the
   Deployment web to 3, so that the comparison has something to show.
3. Run this script in the Playwright image:
     python3 shoot-kubernetes.py <restore point id of shop>
   with BDFU_URL (the installation), BDFU_SPKI (base64 SHA-256 of its certificate's public key, when the certificate is
   not trusted), the token of an administrator called "admin" in /secrets/api.env (BDFU_API_TOKEN=...) and a list of
   the installation's own names that must not appear, one per line, in /work/deny.txt. The output goes to /out.

Only what belongs to the demo cluster is taken: the cluster's own panel, not the list of every cluster above it. A
picture whose text shows a name of the deny list or an address outside the documentation ranges is not saved.
"""
import asyncio, io, ipaddress, os, re, sys
from PIL import Image
from playwright.async_api import async_playwright

BASE = os.environ["BDFU_URL"].rstrip("/")
PIN = os.environ.get("BDFU_SPKI")
token = [l.split("=", 1)[1].strip() for l in open("/secrets/api.env") if l.startswith("BDFU_API_TOKEN=")][0]
DENY = [l.strip().lower() for l in open("/work/deny.txt") if l.strip()]
DOC = [ipaddress.ip_network(n) for n in ("192.0.2.0/24", "198.51.100.0/24", "203.0.113.0/24")]
POINT = sys.argv[1]

def guard(text, name):
    low = text.lower()
    bad = [d for d in DENY if d in low]
    for m in re.findall(r"\b(?:\d{1,3}\.){3}\d{1,3}\b", text):
        try:
            if not any(ipaddress.ip_address(m) in n for n in DOC):
                bad.append(m)
        except ValueError:
            pass
    if bad:
        print(f"{name}: REFUSED, shows {sorted(set(bad))}")
        return False
    return True

async def settle(page, ready="h1", ms=1500):
    await page.wait_for_selector(ready, timeout=60000)
    quiet = 0
    for _ in range(120):
        busy = await page.locator(".mud-progress-linear:visible, .mud-skeleton:visible").count()
        quiet = 0 if busy else quiet + 1
        if quiet >= 4:
            break
        await page.wait_for_timeout(250)
    await page.wait_for_timeout(ms)

def save(png, path):
    Image.open(io.BytesIO(png)).convert("RGB").quantize(colors=256, method=Image.Quantize.MEDIANCUT, dither=Image.Dither.NONE).save(path, optimize=True)

async def main():
    async with async_playwright() as p:
        browser = await p.chromium.launch(args=[f"--ignore-certificate-errors-spki-list={PIN}"] if PIN else [])
        context = await browser.new_context(viewport={"width": 1440, "height": 900}, locale="en-US", timezone_id="Europe/Berlin",
                                            extra_http_headers={"Authorization": f"Bearer {token}"})
        page = await context.new_page()

        # The cluster's own panel (the list above it names every cluster of the installation: not in the picture).
        await page.goto(BASE + "/infrastructure/kubernetes", wait_until="load")
        await settle(page)
        await page.locator("tr", has_text="k8s-shop").first.click()
        await page.wait_for_timeout(1500)
        panel = page.locator(".mud-paper").filter(has=page.get_by_role("tab", name="Volumes", exact=True)).last
        for tab in ["Volumes", "Namespaces"]:
            await panel.get_by_role("tab", name=tab, exact=True).click()
            await page.wait_for_timeout(1000)
            if guard(await panel.inner_text(), f"kubernetes-{tab}"):
                save(await panel.screenshot(), f"/out/kubernetes-cluster{'' if tab == 'Volumes' else '-' + tab.lower()}.png")

        for name, path in [("namespace-restore", f"/restore-namespace/{POINT}"), ("namespace-objects", f"/k8s-objects/{POINT}")]:
            await page.goto(BASE + path, wait_until="load")
            await settle(page)
            if name == "namespace-objects":
                await page.get_by_role("button", name="Compare with the cluster").click()
                await settle(page, ms=3000)
            if guard(await page.inner_text("body"), name):
                save(await page.screenshot(), f"/out/{name}.png")
        await browser.close()

asyncio.run(main())
