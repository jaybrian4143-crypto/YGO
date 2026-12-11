"""Build a self-contained Windows launcher using the pinned upstream release."""
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import urllib.request
import zipfile
from build_server import compile_components

ROOT = Path(__file__).resolve().parent
BUILD = ROOT / "build"
RELEASE = "https://github.com/pixeltris/YgoMaster/releases/download/v1.80/YgoMaster-v1.80.zip"
DIGEST = "ec620f7c56a41f2d660a0566fc194b7bdd253574400b0c1920237d71dc5f5d54"
GROUPS = ("PackShop", "StructureShop", "AccessoryShop", "SpecialShop")


def main():
    version = (ROOT / "VERSION").read_text().strip()
    if not re.fullmatch(r"\d+\.\d+\.\d+", version):
        raise ValueError("VERSION must be a three-part version")
    # The launcher shows this version's section of WHATSNEW.md after an update (src/WhatsNew.cs).
    if not re.search(r"(?m)^## " + re.escape(version) + r"\s*$", (ROOT / "WHATSNEW.md").read_text(encoding="utf-8")):
        raise ValueError("WHATSNEW.md has no section for " + version)
    BUILD.mkdir(exist_ok=True)
    vendor = BUILD / "upstream.zip"
    if not vendor.exists():
        with urllib.request.urlopen(RELEASE, timeout=30) as response:
            vendor.write_bytes(response.read())
    if hashlib.sha256(vendor.read_bytes()).hexdigest() != DIGEST:
        raise ValueError("Upstream release digest mismatch")
    overrides = ROOT / "catalog"
    shop = json.loads((overrides / "Shop.json").read_text(encoding="utf-8"))
    for group in GROUPS:
        if not shop.get(group):
            raise ValueError("Empty shop category " + group)
        for key, item in shop[group].items():
            if not key.isdigit() or not isinstance(item.get("shopId"), int) or item["shopId"] <= 0:
                raise ValueError("Invalid shop ID " + key)
    permitted = {f"YgoMaster/Data/{name}" for name in
                 ("Shop.json", "CardList.json", "Regulation.json", "YdkIds.txt", "ItemID.json")}
    fingerprints = {}
    csc = Path(__import__("os").environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319/csc.exe"
    server, client = compile_components(ROOT, BUILD, csc)
    with zipfile.ZipFile(vendor) as source, zipfile.ZipFile(
            BUILD / "game.zip", "w", compression=zipfile.ZIP_DEFLATED) as out:
        for f in source.infolist():
            if f.is_dir():
                continue
            if not f.filename.startswith("YgoMaster/") or ".." in f.filename.split("/"):
                raise ValueError(f.filename)
            if "/Players/" in f.filename:
                raise ValueError("Player data must never be packaged")
            data = ((overrides / Path(f.filename).name).read_bytes().replace(b"\r\n", b"\n") if f.filename in permitted
                    else source.read(f))
            if f.filename == "YgoMaster/YgoMaster.exe":
                data = server.read_bytes()
            elif f.filename == "YgoMaster/YgoMasterClient.exe":
                data = client.read_bytes()
            out.writestr(f.filename, data)
            if f.filename in permitted or f.filename.endswith((".exe", ".dll", "/ShopPackOdds.json", "/ShopPackOddsVisuals.json")):
                fingerprints[f.filename.removeprefix("YgoMaster/")] = hashlib.sha256(data).hexdigest()
    catalog_hash = fingerprints["Data/Shop.json"]
    source = '[assembly:System.Reflection.AssemblyVersion("' + version + '.0")]\n'
    source += 'static class Release { public const string Version="' + version + '";'
    with zipfile.ZipFile(vendor) as archive:
        settings = archive.read("YgoMaster/Data/Settings.json").decode("utf-8-sig")
    engine_size = re.search(r'"MultiplayerPvpClientDuelDllSize"\s*:\s*(\d+)', settings).group(1)
    source += ' public const int EngineSize=' + engine_size + ';'
    source += ' public const string ShopHash="' + catalog_hash + '";\n'
    source += ' public static readonly string[,] Files = {\n'
    source += ',\n'.join('{"' + name + '","' + value + '"}' for name, value in sorted(fingerprints.items())) + '}; }\n'
    (BUILD / "Release.cs").write_text(source, encoding="utf-8")
    dest = BUILD / version / "YGO-LAN.exe"
    dest.parent.mkdir(exist_ok=True)
    updater = dest.parent / "YGO-Update.exe"
    updater_sources = sorted((ROOT / "updater").glob("*.cs"))
    subprocess.run([str(csc), "/nologo", "/target:winexe", "/optimize+", "/codepage:65001",
                    "/out:" + str(updater), "/reference:System.Windows.Forms.dll,System.Drawing.dll,System.Web.Extensions.dll",
                    str(BUILD / "Release.cs"), *map(str, updater_sources)], check=True)
    options = [str(csc), "/nologo", "/target:winexe", "/optimize+", "/codepage:65001",
                    "/resource:" + str(updater) + ",YGO-Update.exe",
                    "/resource:" + str(ROOT / "YgoMaster-LICENSE.txt") + ",YgoMaster-LICENSE.txt",
                    "/resource:" + str(BUILD / "game.zip") + ",game.zip",
                    "/resource:" + str(ROOT / "WHATSNEW.md") + ",WHATSNEW.md",
                    "/reference:System.Windows.Forms.dll,System.Drawing.dll,System.IO.Compression.dll,System.Web.Extensions.dll,System.Security.dll",
                    str(BUILD / "Release.cs"), *map(str, sorted((ROOT / "src").glob("*.cs")))]
    subprocess.run([options[0], "/out:" + str(dest)] + options[1:], check=True)
    if "--test" in sys.argv:
        tests = BUILD / "Checks.exe"
        subprocess.run([options[0], "/out:" + str(tests), "/main:Checks"] + options[1:] +
                       [str(ROOT / "tests/Checks.cs"), str(ROOT / "tests/HostControls.cs"),
                        str(ROOT / "updater/ReleaseFeed.cs"), str(ROOT / "updater/Install.cs")], check=True)
        report = BUILD / "checks.txt"
        proc = subprocess.run([str(tests), str(report), str(dest)])
        print(report.read_text(encoding="utf-8-sig"))
        proc.check_returncode()
        subprocess.run(["powershell.exe", "-NoProfile", "-File", str(ROOT / "tests/catalog.ps1"),
                        str(BUILD / "game.zip")], check=True)
        subprocess.run(["powershell.exe", "-NoProfile", "-File", str(ROOT / "tests/live-refresh.ps1"),
                        str(BUILD / "game.zip")], check=True)
    print(dest, hashlib.sha256(dest.read_bytes()).hexdigest())
    print({group: len(shop[group]) for group in GROUPS})


if __name__ == "__main__":
    main()
