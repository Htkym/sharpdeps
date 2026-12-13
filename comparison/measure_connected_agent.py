"""Run one read-only, fixed-prompt agent session and retain CLI usage receipts."""
import argparse
import json
import subprocess
import time
from pathlib import Path

PROMPTS = {
    "orleans": "Locate the declarations of IGrainReferenceRuntime, IGrainTimer, and IGrainRuntime. Give each exact repository-relative source file and the 1-based declaration line.",
    "docsource": "Does docs/reference-invocation.md refer to Orleans.Runtime.IGrainReferenceRuntime? Identify the evidence linking the document to the type, and give the exact repository-relative C# declaration file and 1-based line."
}

V1 = {
    "A": ("Where is IDraftService.SaveAsync declared, and which class implements it? Cite the source locations.",
          ("Drafts.cs", "BrowserDraftService", "SaveAsync")),
    "B": ("Which Razor component handles /editor and which method handles its save button? Cite both files.",
          ("LayoutEditor.razor", "LayoutEditor.razor.cs", "SaveDraft")),
    "C": ("How is IDraftService registered? Identify its lifetime, implementation and registration file.",
          ("scoped", "BrowserDraftService", "Endpoints.cs")),
    "D": ("下書き保存について、関連する文書と処理を担当するサービスの宣言ファイルを教えてください。",
          ("drafts.md", "IDraftService", "Drafts.cs")),
    "E": ("Trace BrowserDraftService to DisplayHub across client and server. Give the HTTP method, route and files.",
          ("POST", "/api/drafts", "Drafts.cs", "Endpoints.cs", "DisplayHub")),
}

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("config", type=Path)
parser.add_argument("arm")
parser.add_argument("output", type=Path)
parser.add_argument("neutral_cwd", type=Path)
parser.add_argument("--model", choices=["gpt-6.2-sol", "gpt-6-luna"], default="gpt-6.2-sol")
parser.add_argument("--case", choices=sorted(V1))
args = parser.parse_args()
arm = json.loads(args.config.read_text(encoding="utf-8-sig"))["arms"][args.arm]
if (arm["suite"] == "v1") != bool(args.case):
    parser.error("Use --case only with the v1 comparison fixture, and specify one case per run")
tools = (["codegraph_explore"] if args.arm == "codegraph" else
         ["locate", "inspect", "relations", "read", "check_docs"]) if args.case else {"find": ["find_symbols"], "codegraph": ["codegraph_search"], "lookup": ["lookup"],
         "graphify": ["shortest_path", "get_node", "query_graph", "get_neighbors"], "docs-find": ["find_symbols", "relations"]}[arm["recipe"]]
command = ["codex", "exec", "--ignore-user-config", "--sandbox", "read-only", "--ephemeral", "--json",
           "--skip-git-repo-check", "-C", str(args.neutral_cwd), "-m", args.model]
for key, value in {"approval_policy": "never", "web_search": "disabled", "model_reasoning_effort": "low",
                   "mcp_servers.research.command": arm["command"][0], "mcp_servers.research.args": arm["command"][1:],
                   "mcp_servers.research.cwd": arm["cwd"], **{"mcp_servers.research.env." + k: v for k, v in arm.get("env", {}).items()},
                   **{"mcp_servers.research.tools." + k + ".approval_mode": "approve" for k in tools}}.items():
    command += ["-c", key + "=" + json.dumps(value, ensure_ascii=False)]
prompt = V1[args.case][0] if args.case else PROMPTS[arm["suite"]] + " Use only the research MCP server for evidence. Do not use the shell, network, or other tools. Return a concise answer."
args.output.mkdir(exist_ok=False)
(args.output / "request.json").write_text(json.dumps({"argv": command, "prompt": prompt}, indent=2), encoding="utf-8")
start = time.monotonic()
with (args.output / "transcript.jsonl").open("wb") as events, (args.output / "stderr.txt").open("wb") as errors:
    p = subprocess.run(command + [prompt], stdout=events, stderr=errors, stdin=subprocess.DEVNULL, timeout=300)
stream = [json.loads(x) for x in (args.output / "transcript.jsonl").read_text(encoding="utf-8").splitlines() if x.startswith("{")]
usage = [e["usage"] for e in stream if e["type"] == "turn.completed"]
done = [e["item"] for e in stream if e["type"] == "item.completed"]
receipt = {"exit": p.returncode, "elapsed_seconds": time.monotonic()-start, "usage": usage,
           "tools": [{k: x[k] for k in ("type", "server", "tool", "status") if k in x} for x in done if x["type"] not in ("agent_message", "reasoning")],
           "answer": next((x["text"] for x in reversed(done) if x["type"] == "agent_message"), "")}
if args.case:
    calls = receipt["tools"]
    adopted = any(x.get("server") == "research" and x.get("tool") in tools and x.get("status") == "completed"
                  for x in calls)
    missing = [term for term in V1[args.case][1] if term.casefold() not in receipt["answer"].casefold()]
    receipt.update(model=args.model, case=args.case, arm=args.arm, adopted=adopted, missing=missing,
                   within_budget=args.case != "D" or len(calls) <= 6)
(args.output / "summary.json").write_text(json.dumps(receipt, ensure_ascii=False, indent=2), encoding="utf-8")
print(json.dumps(receipt, ensure_ascii=False))
if args.case and (not adopted or missing or not receipt["within_budget"]):
    raise SystemExit(1)
if p.returncode or not usage or not receipt["tools"]:
    raise SystemExit(1)
