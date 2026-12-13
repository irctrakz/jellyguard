
"""Check endpoint layout with Jellyfin 12.4's real input initialization callbacks."""
import argparse
import html
import json
from pathlib import Path
import re
import subprocess
import tarfile
import tempfile

ROOT = Path(__file__).resolve().parents[2]
PAGE = "src/Jellyfin.Plugin.Wgslirp/Configuration/dashboard.html"

MEASURE = """
document.registerElement = (name, definition) => {
 for (const el of document.querySelectorAll('input[is="' + name + '"]')) {
  definition.prototype.createdCallback.call(el);
  definition.prototype.attachedCallback.call(el);
 }
};
const dependency = id => ({
 A: { orsay: false },
 Ay: { addEventListener: (target, ...args) => target.addEventListener(...args) },
});
(INPUT_MODULE)({}, {}, dependency);
document.getElementById('wgServerKey').placeholder = 'Leave blank to generate a key';
for (const input of document.querySelectorAll('input[is="emby-checkbox"]')) {
 input.classList.add('emby-checkbox');
 input.nextElementSibling.insertAdjacentHTML('afterend', '<span class="checkboxOutline" aria-hidden="true"></span>');
}
for (const button of document.querySelectorAll('button[is="emby-button"]')) button.classList.add('emby-button');
const rect = id => document.getElementById(id).getBoundingClientRect();
const boxes = [...document.querySelectorAll('section, input, button, .fieldDescription')].map(el => el.getBoundingClientRect().right);
const portTips = [...document.querySelectorAll('.wg-port-info')].map(button => {
 const input = button.parentElement.querySelector('input');
 const popup = document.getElementById(button.getAttribute('popovertarget'));
 const inputTop = rect(input.id).top;
 const label = input.labelElement.getBoundingClientRect();
 const trigger = button.getBoundingClientRect();
 const startsClosed = !popup.matches(':popover-open');
 button.click();
 const opens = popup.matches(':popover-open');
 const bounds = popup.getBoundingClientRect();
 const staysAligned = inputTop === rect(input.id).top;
 button.click();
 return {
  input: input.id, label: input.labelElement.textContent, describesInput: input.getAttribute('aria-describedby') === popup.id,
  type: button.type, startsClosed, opens, closes: !popup.matches(':popover-open'),
  staysAligned, touchTarget: trigger.width >= 24 && trigger.height >= 24,
  besideLabel: trigger.left >= label.right && trigger.bottom <= inputTop,
  fits: bounds.width > 0 && bounds.height > 0 && bounds.left >= 0 && bounds.right <= innerWidth + 1 && bounds.top >= 0 && bounds.bottom <= innerHeight,
  nearTrigger: bounds.left < trigger.right && bounds.right > trigger.left &&
   Math.min(Math.abs(bounds.top - trigger.bottom), Math.abs(trigger.top - bounds.bottom)) <= 12,
 };
});
document.documentElement.dataset.layout = JSON.stringify({
 width: innerWidth,
 right: Math.max(...boxes),
 portTips,
 height: Math.ceil(document.querySelector('section').getBoundingClientRect().bottom + 12),
 labels: [...document.querySelectorAll('input[is="emby-input"]')].map(el => [
  el.id, el.labels.length, el.labelElement.textContent,
  el.labelElement.getBoundingClientRect().bottom - el.getBoundingClientRect().top,
 ]),
 help: [['wgPublicHost', 'wgPublicHelp'], ['wgKeepalive','wgKeepaliveHelp'],
        ['wgServerKey','wgServerKeyHelp'], ['wgSubnet','wgSubnetHelp']].map(([input, hint]) => {
  const el = document.getElementById(input);
  const help = document.getElementById(hint) || el.nextElementSibling;
  return [input, help.getBoundingClientRect().top - rect(input).bottom];
 }),
 alignment: [['wgPublicHost','wgVirtualAddress'],['wgPublicPort','wgHostPort'],
             ['wgPublicPort','wgListenPort'],['wgHostAddress','wgHostPort'],
             ['wgMtu','wgServerKey'],['wgKeepalive','wgServerKey']].map(([a,b]) => rect(a).top - rect(b).top),
});
"""

def jellyfin_assets(archive):
    css = []
    module = None
    with tarfile.open(archive, "r|gz") as tar:
        for entry in tar:
            if not entry.isfile() or not entry.name.endswith((".css", "/main.jellyfin.bundle.js")):
                continue
            data = tar.extractfile(entry).read().decode("utf-8")
            if entry.name.endswith(".css"):
                if any(selector in data for selector in (".emby-input", ".inputContainer", ".checkboxOutline")):
                    css.append(data)
            else:
                marker = data.index('document.registerElement("emby-input"')
                start = list(re.finditer(r'\b\d+:(function\(e,t,n\)\{)', data[:marker]))[-1].start(1)
                end = marker + re.search(r'}(?=,\d+:function\()', data[marker:]).end()
                module = data[start:end]
    if module is None or not css:
        raise ValueError("Jellyfin 12.4 input module or styles not found")
    return "".join(css), module

def render(browser, folder, css, module, source, width, font, screenshot=None):
    style = re.search(r"<style>.*?</style>", source, re.S).group()
    section = re.search(r'<section class="wg-panel" aria-labelledby="wgEndpointsTitle">.*?</section>', source, re.S).group()
    dark = ("html{font:" + str(font) + "px/1.45 Arial,sans-serif;color:#ccc;background:#101010}"
            "body{margin:0;overflow:hidden}.emby-input{background:#262626;color:inherit;border:1px solid #555;border-radius:3px}"
            ".emby-button{background:#444;color:#eee}.button-submit{background:#00a4dc;color:#101010}"
            "#wgslirpPage .wg-content{padding-block:0!important}")
    page = ('<!doctype html><meta charset="utf-8"><style>' + css + dark + '</style>' + style
            + '<div id="wgslirpPage" class="page type-interior pluginConfigurationPage"><div data-role="content">'
            + '<div class="content-primary wg-content">' + section + '</div></div></div>'
            + '<script>' + MEASURE.replace("INPUT_MODULE", module) + '</script>')
    fixture = folder / "layout.html"
    def write_frame(height):
        fixture.write_text(
            '<!doctype html><style>body{margin:0;background:#101010}iframe{border:0;display:block}</style>'
            f'<iframe width="{width}" height="{height}" srcdoc="{html.escape(page, quote=True)}" '
            'onload="document.documentElement.dataset.layout=this.contentDocument.documentElement.dataset.layout"></iframe>',
            encoding="utf-8")
    write_frame(2600)
    args = [str(browser), "--headless", "--disable-gpu", "--disable-background-networking", "--no-first-run",
            "--no-default-browser-check", "--hide-scrollbars", "--force-device-scale-factor=1",
            f"--user-data-dir={folder / 'profile'}"]
    result = subprocess.run(args + [f"--window-size={width},2600", "--dump-dom", fixture.as_uri()],
                            check=True, capture_output=True, encoding="utf-8", errors="replace", timeout=25)
    match = re.search(r'data-layout="([^"]+)"', result.stdout.split("<head>", 1)[0])
    if not match:
        raise RuntimeError("Jellyfin's input module did not report browser geometry")
    metrics = json.loads(html.unescape(match.group(1)))
    if screenshot:
        write_frame(metrics["height"])
        subprocess.run(args + [f'--window-size={width},{metrics["height"]}', f"--screenshot={screenshot}", fixture.as_uri()],
                       check=True, capture_output=True, timeout=25)
    return metrics

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--jellyfin-archive", required=True, type=Path)
    parser.add_argument("--browser", required=True, type=Path)
    parser.add_argument("--screenshots", type=Path)
    parser.add_argument("--baseline-commit")
    args = parser.parse_args()
    css, module = jellyfin_assets(args.jellyfin_archive)
    source = (ROOT / PAGE).read_text(encoding="utf-8")
    with tempfile.TemporaryDirectory(prefix="jellyguard-layout-") as temporary:
        folder = Path(temporary)
        if args.baseline_commit:
            original = subprocess.check_output(["git", "show", args.baseline_commit + ":" + PAGE], cwd=ROOT).decode("utf-8")
            baseline = render(args.browser, folder, css, module, original, 1120, 16)
            assert any(count > 1 for _,count,_,_ in baseline["labels"]), baseline
            assert any(gap < 0 for _,gap in baseline["help"]), baseline
            print("Baseline reproduces duplicated labels and overlapping help")
        if args.screenshots:
            args.screenshots.mkdir(parents=True, exist_ok=True)
        for width, font in ((1120, 16), (950, 20), (701, 16), (700, 16), (390, 16), (320, 16)):
            name = {1120: "desktop", 390: "mobile"}.get(width)
            screenshot = args.screenshots / f"jellyguard-1.0.0.2-{name}.png" if args.screenshots and name else None
            layout = render(args.browser, folder, css, module, source, width, font, screenshot)
            assert layout["width"] == width and layout["right"] <= width + 1, layout
            assert all(count == 1 and text and overlap <= 0 for _, count, text, overlap in layout["labels"]), layout
            assert all(gap >= 3 for _, gap in layout["help"]), layout
            assert {tip["input"]: tip["label"] for tip in layout["portTips"]} == {
                "wgListenPort": "Helper UDP Port", "wgHostPort": "Host destination port",
            }, layout
            for tip in layout["portTips"]:
                assert tip["type"] == "button" and all(tip[key] for key in (
                    "describesInput", "startsClosed", "opens", "closes", "staysAligned", "touchTarget", "besideLabel", "fits", "nearTrigger",
                )), tip
            if width > 700:
                assert all(abs(offset) < 1 for offset in layout["alignment"]), layout
            print(f"{width}px at {font}px text: labels, port tooltips and responsive bounds passed")

if __name__ == "__main__":
    main()

