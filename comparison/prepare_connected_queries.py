"""Materialize an isolated, source-verified configuration for the connected MCP benchmark."""
import argparse
import copy
import hashlib
import json
import sqlite3
from pathlib import Path


HERE = Path(__file__).resolve().parent


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("settings", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    settings = load(args.settings)
    corpus = load(HERE / "connected-query-workload.json")
    tasks = corpus["tasks"]
    arms = {}

    def product(group, suite, recipe, name, catalog=False):
        entry = settings[group]
        cwd = Path(entry["roots"]["doc" if suite == "docsource" else "source"]).resolve(strict=True)
        key = "doc" if suite == "docsource" else "source"
        index = cwd / entry.get("indexes", {}).get(key, ".sharpdeps/index.sqlite")
        if catalog:
            legacy = index.resolve(strict=True)
            cwd = Path(settings["catalog"]["root"]).resolve(strict=True)
            index = (cwd / settings["catalog"]["index"]).resolve(strict=True)
            if legacy == index:
                raise ValueError("Catalog comparison needs a distinct candidate-written index")
        command = [s.replace("{root}", str(cwd)).replace("{index}", str(index)) for s in entry["command"]]
        if Path(command[0]).parent != Path("."):
            command[0] = str(Path(command[0]).resolve(strict=True))
        arm = {"recipe": recipe, "suite": suite, "cwd": str(cwd), "command": command, "env": entry.get("env", {})}
        for task in tasks[suite]:
            for t in task.get("symbols", [task]):
                if digest(cwd / t["path"]) != t["sha256"]:
                    raise ValueError("Source digest differs: " + str(cwd / t["path"]))
                if "doc" in t and digest(cwd / t["doc"]) != t["doc_sha256"]:
                    raise ValueError("Document digest differs: " + str(cwd / t["doc"]))
        if recipe == "relations":
            term = tasks[suite][0]
            with sqlite3.connect(index.as_uri() + "?mode=ro", uri=True) as db:
                rows = db.execute("""
                    SELECT DISTINCT e.source,e.target FROM graph_relations e
                    JOIN graph_symbols s ON s.generation=e.generation AND s.id=e.source
                    JOIN graph_symbols t ON t.generation=e.generation AND t.id=e.target
                    WHERE s.full_name=? AND t.full_name=? AND e.kind='calls' AND e.path=? AND e.start_line=?
                      AND e.generation=(SELECT active_generation FROM metadata)
                    """, (term["name"], term["target"], term["path"], term["line"])).fetchall()
                if len(rows) != 1:
                    raise ValueError("Cannot bind the expected source call: " + str(rows))
                ids = list(rows[0])
                if term.get("ids", ids) != ids:
                    raise ValueError("Old and new arms must query the same index")
                term["ids"] = ids
        arms[name] = arm

    for group in ("baseline", "candidate", "codegraph"):
        prefix = {"baseline": "baseline", "candidate": "final", "codegraph": "codegraph"}[group]
        recipe = "codegraph" if group == "codegraph" else "find"
        product(group, "orleans", recipe, "codegraph" if group == "codegraph" else prefix + "-find")
        product(group, "batch", recipe, prefix + "-batch")
        product(group, "typed", recipe + "-typed", prefix + "-typed")
        if group != "codegraph":
            product(group, "docsource", "docs-find", prefix + "-doc")
            product(group, "relations", "relations", prefix + "-relations")
    for suite, label in (("orleans","name"), ("docsource","doc"), ("batch","batch"), ("typed","typed")):
        product("candidate", suite, "lookup-typed" if suite == "typed" else "lookup", "lookup-" + label)
    product("codegraph", "typed", "codegraph-typed-top", "codegraph-typed-top")
    product("codegraph", "batch", "codegraph-parallel", "codegraph-parallel")
    for recipe in ("graphify", "graphify-parallel", "graphify-one"):
        product("graphify", "docsource", recipe, recipe)
    if "catalog" in settings:
        index = (Path(settings["catalog"]["root"]) / settings["catalog"]["index"]).resolve(strict=True)
        with sqlite3.connect(index.as_uri() + "?mode=ro", uri=True) as db:
            if db.execute("SELECT 1 FROM graph_exact_catalog WHERE generation=(SELECT active_generation FROM metadata)").fetchone() is None:
                raise ValueError("Missing persisted exact-name catalog in candidate-written index")
        tasks["catalog-relations"] = copy.deepcopy(corpus["tasks"]["relations"])
        tasks["catalog-relations"][0].pop("ids", None)
        for suite, recipe, label in [("orleans", "find", "final-find"), ("typed", "find-typed", "final-typed"),
                                     ("batch", "find", "final-batch"), ("orleans", "lookup", "lookup-name"),
                                     ("typed", "lookup-typed", "lookup-typed"), ("batch", "lookup", "lookup-batch"),
                                     ("catalog-relations", "relations", "final-relations")]:
            product("candidate", suite, recipe, "catalog-" + label, catalog=True)
    result = {"tasks": tasks, "arms": arms,
              "parity": [["baseline-" + s, "final-" + s] for s in ["find", "doc", "batch", "typed", "relations"]]}
    with args.output.open("x", encoding="utf-8") as output:
        json.dump(result, output, indent=2)


if __name__ == "__main__":
    main()
