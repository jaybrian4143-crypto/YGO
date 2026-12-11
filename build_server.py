"""Build the YgoMaster v1.80 components from their pinned projects."""
import hashlib
from pathlib import Path, PurePosixPath
import subprocess
import tempfile
import urllib.request
import xml.etree.ElementTree as ET
import zipfile

COMMIT = "56e94991bbe1d454d054a3f3727bc8c8c286d9cc"
SOURCE_SHA256 = "c65943feef8b3480a6741d7d3e7188fb321499ab6fe941c23321046175be5867"


def compile_components(root, build, csc):
    archive = build / "server-source.zip"
    if not archive.exists():
        url = f"https://codeload.github.com/pixeltris/YgoMaster/zip/{COMMIT}"
        with urllib.request.urlopen(url, timeout=30) as response:
            archive.write_bytes(response.read())
    if hashlib.sha256(archive.read_bytes()).hexdigest() != SOURCE_SHA256:
        raise ValueError("Upstream server source digest mismatch")
    prefix = f"YgoMaster-{COMMIT}/"
    with zipfile.ZipFile(archive) as source:
        server = compile_project(source, prefix + "YgoMasterServer/", "YgoMaster.csproj",
                                 root / "server/shop.patch", build, csc)
        client = compile_project(source, prefix, "YgoMasterClient.csproj",
                                 root / "client/pve-text.patch", build, csc,
                                 root / "client")
    return server, client


def compile_project(source, prefix, project_file, patch, build, csc, translations=None):
    with tempfile.TemporaryDirectory(prefix="ygo-build-") as tmp:
        base = Path(tmp)
        project = ET.fromstring(source.read(prefix + project_file))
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
        subprocess.run(["git", "apply", "--whitespace=error", str(patch)],
                       cwd=base, check=True)
        output = build / (project.findtext(".//{*}AssemblyName") + ".exe")
        references = [el.attrib["Include"] + ".dll" for el in project.findall(".//{*}Reference")]
        response = base / "compile.rsp"
        options = []
        defines = "TRACE"
        if translations is not None:
            defines += ";YGO_MASTER_CLIENT"
            subprocess.run(["git", "apply", "--whitespace=error", str(translations / "llm-advisor.patch")], cwd=base, check=True)
            files.extend(str(translations / name) for name in ("PveText.cs", "LlmAgentCore.cs", "LlmAdvisor.cs"))
            options.append("/resource:" + str(translations / "DuelStarter.zh-TW.json") + ",DuelStarter.zh-TW.json")
        else:
            server_dir = patch.parent
            subprocess.run(["git", "apply", "--whitespace=error", str(server_dir / "live-refresh.patch")], cwd=base, check=True)
            files.extend(str(path) for path in (server_dir / "LiveRefresh.cs", server_dir / "SaveMerge.cs",
                                                server_dir.parent / "src/HostRefreshChannel.cs"))
            references.append("System.Web.Extensions.dll")
        response.write_text("\n".join('"' + f + '"' for f in files), encoding="utf-8-sig")
        target = project.findtext(".//{*}OutputType").lower()
        subprocess.run([str(csc), "/nologo", "/target:" + target, "/platform:x64", "/unsafe+", "/optimize+",
                        "/define:" + defines, "/codepage:65001", "/out:" + str(output),
                        "/reference:" + ",".join(references), *options, "@compile.rsp"], cwd=base, check=True)
        return output
