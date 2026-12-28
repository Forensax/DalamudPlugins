"""Compare upstream sources as data. Only --publish may create issues."""

import argparse
import difflib
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
from urllib.parse import quote

REPO = "Forensax/DalamudPlugins"
# Last reviewed TextAdvance master and the Navex 1.0.3.0 interface used by QuestNavCN.
UPSTREAMS = {
    "TextAdvance": ("NightmareXIV/TextAdvance", "master", "9dee62760472b08a7c36c596c64e4dfbfdc5cf8b"),
    "Navex": ("AtmoOmen/Navex", "main", "1269656d24425de45747d68e835234b3d3d828f3"),
}
MARKER = re.compile(r"<!-- quest-nav-monitor (TextAdvance|Navex) ([a-f0-9]{40}) -->")

TARGETS = "任务目标与图标识别"
FLAGS = "地图旗标与坐标"
TRAVEL = "骑乘、飞行与移动技能"
MOVEMENT = "路径执行、到达与停止"
CHECKS = {
    TARGETS: "检查 `TargetFinder.cs`，用 `/qnav` 复测追踪任务、附近 NPC 和任务物体。",
    FLAGS: "在当前地图放置旗标，用 `/qnav flag` 核对落点和楼层。",
    TRAVEL: "检查 `Plugin.cs` 的骑乘和飞行条件，分别复测地面与空中移动。",
    MOVEMENT: "验证抵达距离、卡住重试和 `/qnav stop`，确认其他插件的导航能正常接管。",
}
TEXT_RULES = {
    TARGETS: r"IsMTQ|GetNearestMTQ|MoveToQuest|Quest(?:Id|Manager|Link|Todo|Array)|"
             r"NamePlateIcon|EventIcon|MSQ|ImportantSide|Side(?:Initiate|Progress)|"
             r"EventObj(?:Name)?Whitelist|EligibleMapMarker|marker\.|ObjectKind\.Event",
    FLAGS: r"MoveToFlag|FlagMapMarker|FlagMarkerCount|PointOnFloor|WorldToMap|MapToWorld",
    TRAVEL: r"CanFly|FlyIfCan|Flight|Mount|Sprint|Peloton|Jumping|ActionType\.GeneralAction",
    MOVEMENT: r"MoveToPosition|MoveTo[23]DPoint|WaitUntilArrival|MoveManager\.|Pathfind|Stuck|NearestPoint",
}


def run(*args):
    return subprocess.check_output(args, encoding="utf-8").strip()


def git(repo, *args):
    return run("git", "-C", repo, *args)


def normalized_lines(source):
    source = re.sub(r"/\*.*?\*/", "", source, flags=re.S)
    scope = ""
    for line in source.splitlines():
        line = line.split("//", 1)[0].strip()
        if not line or line in ("{", "}") or line.startswith(("using ", "namespace ", "PluginLog.", "this.Log(")):
            continue
        # Include the method name so edits to coordinates or thresholds retain context.
        member = re.match(r"(?:public|private|internal|protected)\s+.*?\b(\w+)\s*\(", line)
        if member:
            scope = member[1]
        if scope not in ("InteractWithDataID", "Log"):
            yield scope + " " + " ".join(line.split())


def text_files(repo, sha):
    files = {}
    for row in git(repo, "ls-tree", "-r", sha, "--", "TextAdvance").splitlines():
        metadata, path = row.split("\t", 1)
        if path.endswith(".cs"):
            files[path] = metadata.split()[-1]
    return files


def text_changes(repo, base, head):
    # Read both sides of renames and deletions, without executing upstream code.
    before, after = text_files(repo, base), text_files(repo, head)
    findings = {}
    for path in sorted(before.keys() | after.keys()):
        if before.get(path) == after.get(path):
            continue
        if "/Executors/" in path or "/Readers/" in path:
            continue
        if "/Gui/" in path and not path.endswith("/EntityOverlay.cs"):
            continue
        versions = []
        for files in (before, after):
            source = git(repo, "cat-file", "blob", files[path]) if path in files else ""
            versions.append(list(normalized_lines(source)))
        delta = difflib.unified_diff(*versions, n=0)
        lines = [line[1:] for line in delta if line.startswith(("+", "-")) and not line.startswith(("+++", "---"))]
        if not lines:
            continue
        topics = {topic for topic, rule in TEXT_RULES.items()
                  if any(re.search(rule, line, re.I) for line in lines)}
        if "/Navmesh/" in path and any("NoInteract" not in line and "AutoInteract" not in line for line in lines):
            topics.add(MOVEMENT)
        if topics:
            findings[path] = topics
    return findings


IPC = "src/Navex/Integration/PluginIPC.cs"
RUNTIME = "src/Navex/Runtime/"
# Registration lambdas infer their return types from these C# members.
ENDPOINTS = {
    "Nav.IsReady": (RUNTIME + "NavDataLoader.cs", "IsReady"),
    "Nav.IsGroundReady": (RUNTIME + "NavDataLoader.cs", "IsGroundReady"),
    "Nav.IsFlightReady": (RUNTIME + "NavDataLoader.cs", "IsFlightReady"),
    "Query.Ground.NearestPoint": (RUNTIME + "NavigationService.cs", "FindNearestGroundPoint"),
    "Query.ResolveFlag": (RUNTIME + "NavigationService.cs", "ResolveFlag"),
    "Move.CurrentPlanID": (RUNTIME + "NavigationMoveExecutor.cs", "CurrentPlanID"),
    "Move.Execute": (RUNTIME + "NavigationMoveExecutor.cs", "ExecutePlan"),
    "Plan.Create": (IPC, "CreatePlan"),
    "Plan.Release": (IPC, "ReleasePlan"),
    "Plan.GetInfo": (IPC, "GetPlanInfo"),
}
ENUMS = {
    "NavigationMode": "src/Navex.Core/Navigation/Enums/NavigationMode.cs",
    "NavigationPlanState": RUNTIME + "NavigationPlanState.cs",
}


def navex_contract(files):
    ipc = files[IPC]
    registrations = {
        match[1]: match[0] for match in re.finditer(
            r'\bRegister(?:Func|Action)(?:<[^;]+?>)?\s*\(\s*"([\w.]+)"[^;]*;', ipc
        )
    }
    prefix = re.search(r'\bIPC_PREFIX\s*=\s*"([^"]*)"', ipc)
    contract = {"IPC_PREFIX": prefix[1] if prefix else ""}
    for endpoint, (path, member) in ENDPOINTS.items():
        declaration = re.search(
            rf"(?:public|private|internal)\s+([^;{{}}]+?\b{member}\b[^;{{}}]*?)(?:=>|{{)",
            files[path],
        )
        registration = registrations.get(endpoint, "")
        signature = declaration[1] if declaration else ""
        contract[endpoint] = (re.sub(r"\s+", "", registration), re.sub(r"\s+", "", signature))
    for name, path in ENUMS.items():
        match = re.search(rf"\benum {name}\b[^{{]*{{([^}}]+)}}", files[path])
        contract[name] = re.sub(r"\s+", "", match[1]).rstrip(",") if match else ""
    return contract


def navex_changes(repo, base, head):
    paths = set(ENUMS.values()) | {path for path, _ in ENDPOINTS.values()}
    contracts = []
    for sha in (base, head):
        existing = set(git(repo, "ls-tree", "-r", "--name-only", sha).splitlines())
        files = {}
        for path in paths:
            source = git(repo, "show", f"{sha}:{path}") if path in existing else ""
            files[path] = " ".join(re.sub(r"//[^\n]*|/\*.*?\*/", "", source, flags=re.S).split())
        contracts.append(navex_contract(files))
    before, after = contracts
    # A removed endpoint may already have been reported. Continue checking the others.
    if not any(before[key][0] or after[key][0] for key in ENDPOINTS):
        raise ValueError("无法解析 Navex 接口注册，请检查上游结构和监控规则。")
    findings = {}
    for key in before:
        if before[key] != after[key]:
            topics = {MOVEMENT}
            if key == "Query.ResolveFlag":
                topics.add(FLAGS)
            if key in ("NavigationMode", "Nav.IsFlightReady"):
                topics.add(TRAVEL)
            findings[key] = topics
    return findings


def cursors(pages):
    latest = {}
    for page in pages:
        for issue in page:
            if "pull_request" in issue or issue["user"]["login"] != "github-actions[bot]":
                continue
            marker = MARKER.search(issue.get("body") or "")
            if marker:
                latest.setdefault(marker[1], marker[2])
    return latest


def report(name, upstream, base, head, findings):
    url = f"https://github.com/{upstream}"
    lines = [
        f"上游差异 [{base[:8]} → {head[:8]}]({url}/compare/{base}...{head})",
        f" · [最新提交]({url}/commit/{head})", "",
    ]
    if not findings:
        return "\n".join(lines + ["未发现影响 QuestNav CN 的变化。"])
    if name == "Navex":
        lines.append("请核对共享封装 [NavexIpc.cs](https://github.com/Forensax/DalamudPlugins/blob/main/shared/Navex/NavexIpc.cs) 与上游 IPC 声明。")
    else:
        lines.append("请对照 [QuestNav CN](https://github.com/Forensax/DalamudPlugins/tree/main/plugins/QuestNavCN) 检查国服是否受影响。")
    lines.extend(["", "### 变动范围", ""])
    for item, topics in findings.items():
        label = quote(item, safe="/._-") if name == "TextAdvance" else item
        lines.append(f"- `{label}` 涉及{'、'.join(sorted(topics))}")
    lines.extend(["", "### 回归检查", ""])
    for topic, task in CHECKS.items():
        if any(topic in topics for topics in findings.values()):
            lines.append(f"- [ ] {task}")
    lines.extend(["", f"<!-- quest-nav-monitor {name} {head} -->"])
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("source", choices=UPSTREAMS)
    parser.add_argument("--publish", action="store_true", help="对命中的变化创建 Issue")
    args = parser.parse_args()
    pages = json.loads(run(
        "gh", "api", f"repos/{REPO}/issues?state=all&creator=github-actions%5Bbot%5D&per_page=100",
        "--paginate", "--slurp",
    ))
    name = args.source
    upstream, branch, initial = UPSTREAMS[name]
    base = cursors(pages).get(name, initial)
    with tempfile.TemporaryDirectory() as tmp:
        repo = Path(tmp) / name
        run("gh", "repo", "clone", upstream, repo, "--", "--bare", "--single-branch", "--no-tags", "--branch", branch)
        head = git(repo, "rev-parse", "HEAD")
        git(repo, "merge-base", "--is-ancestor", base, head)
        check = text_changes if name == "TextAdvance" else navex_changes
        findings = {} if head == base else check(repo, base, head)
        body = report(name, upstream, base, head, findings)
        summary = f"## {name}\n\n{body}\n"
        if findings and args.publish:
            title = f"[QuestNavCN] 请核对 {name} {'导航' if name == 'TextAdvance' else '接口'}变化 · {head[:8]}"
            path = Path(tmp) / "issue.md"
            path.write_text(body, encoding="utf-8")
            link = run("gh", "issue", "create", "--repo", REPO, "--title", title, "--body-file", path)
            summary += f"\n[查看 Issue]({link})\n"
        print(summary)
        if "GITHUB_STEP_SUMMARY" in os.environ:
            with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as output:
                print(summary, file=output)


if __name__ == "__main__":
    main()
