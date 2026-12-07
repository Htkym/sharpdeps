"""Copy the pinned sources into new CodeGraph and document benchmark workspaces."""
import argparse
import hashlib
import json
import shutil
import subprocess
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("orleans_checkout", type=Path)
    parser.add_argument("work", type=Path)
    args = parser.parse_args()
    comparison = Path(__file__).resolve().parent
    spec = json.loads((comparison / "connected-query-workload.json").read_text(encoding="utf-8"))
    root = args.orleans_checkout.resolve(strict=True)
    if subprocess.check_output(["git", "-C", root, "rev-parse", "HEAD"], text=True).strip() != spec["orleans_commit"]:
        raise ValueError("The Orleans checkout must be at the pinned revision")
    paths = subprocess.check_output(["git", "-C", root, "ls-files", "-z", "--",
                                     *["src/" + name for name in spec["source_projects"]]]).decode().split("\0")
    paths = sorted(path for path in paths if path.endswith(".cs"))
    manifest = hashlib.sha256()
    for path in paths:
        digest = hashlib.sha256((root / path).read_bytes()).hexdigest()
        manifest.update(f"{path}\t{digest}\n".encode())
    if len(paths) != spec["source_count"] or manifest.hexdigest() != spec["source_manifest_sha256"]:
        raise ValueError("Source manifest differs; use an unmodified checkout with core.autocrlf=false")
    code = args.work / "orleans-codegraph"
    docs = [args.work / "docs-sharpdeps", args.work / "docs-graphify"]
    if any(d.exists() for d in [code, *docs]):
        raise FileExistsError("The three corpus destinations must be new")
    for path in paths:
        target = code / path
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(root / path, target)
    reference = spec["tasks"]["docsource"][0]["path"]
    for dst in docs:
        shutil.copytree(comparison / "connected-query-fixture", dst)
        (dst / reference).parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(root / reference, dst / reference)


if __name__ == "__main__":
    main()
