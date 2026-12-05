"""Build the pinned MIT-licensed YgoMaster server with the storefront patch."""
import hashlib
from pathlib import Path, PurePosixPath
import subprocess
import tempfile
import urllib.request
import xml.etree.ElementTree as ET
import zipfile

COMMIT = "56e94991bbe1d454d054a3f3727bc8c8c286d9cc"
SOURCE_SHA256 = "c65943feef8b3480a6741d7d3e7188fb321499ab6fe941c23321046175be5867"


def compile_server(root, build, csc):
    archive = build / "server-source.zip"
    if not archive.exists():
        url = f"https://codeload.github.com/pixeltris/YgoMaster/zip/{COMMIT}"
        with urllib.request.urlopen(url, timeout=30) as response:
            archive.write_bytes(response.read())
    if hashlib.sha256(archive.read_bytes()).hexdigest() != SOURCE_SHA256:
        raise ValueError("Upstream server source digest mismatch")
    prefix = f"YgoMaster-{COMMIT}/YgoMasterServer/"
    with tempfile.TemporaryDirectory(prefix="ygo-server-build-") as tmp, zipfile.ZipFile(archive) as source:
        base = Path(tmp)
        project = ET.fromstring(source.read(prefix + "YgoMaster.csproj"))
        files = []
        for element in project.findall(".//{*}Compile"):
            name = PurePosixPath(element.attrib["Include"].replace("\\", "/"))
            if name.is_absolute() or ".." in name.parts or name.suffix != ".cs":
                raise ValueError(f"Unexpected server source file: {name}")
            dest = base / name
            dest.parent.mkdir(parents=True, exist_ok=True)
            content = source.read(prefix + str(name)).decode("utf-8-sig")
            dest.write_bytes(content.replace("\r\n", "\n").encode("utf-8"))
            files.append(str(Path(name)))
        subprocess.run(["git", "apply", "--whitespace=error", str(root / "server/shop.patch")],
                       cwd=base, check=True)
        output = build / "YgoMaster.exe"
        references = [el.attrib["Include"] + ".dll" for el in project.findall(".//{*}Reference")]
        response = base / "compile.rsp"
        response.write_text("\n".join('"' + f + '"' for f in files), encoding="utf-8-sig")
        subprocess.run([str(csc), "/nologo", "/target:exe", "/platform:x64", "/unsafe+", "/optimize+",
                        "/define:TRACE", "/codepage:65001", "/out:" + str(output),
                        "/reference:" + ",".join(references), "@compile.rsp"], cwd=base, check=True)
        return output
