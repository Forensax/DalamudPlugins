import argparse
import json
import time
from pathlib import Path

REQUIRED_FIELDS = {
    "Name",
    "InternalName",
    "AssemblyVersion",
    "DalamudApiLevel",
    "DownloadLinkInstall",
}


def load_json(path: Path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def main() -> None:
    parser = argparse.ArgumentParser(description="更新或校验 pluginmaster.json")
    parser.add_argument("--manifest", required=True, help="插件清单 JSON（如构建产出的 <Plugin>.json 或 repo.json）")
    parser.add_argument("--download-url", required=True, help="Release 压缩包下载地址")
    parser.add_argument("--repo-url", default="", help="覆盖 RepoUrl")
    parser.add_argument("--icon-url", default="", help="覆盖 IconUrl")
    parser.add_argument("--changelog", default="", help="更新日志（留空则保留原值）")
    parser.add_argument("--output", default="pluginmaster.json", help="目标 pluginmaster.json 路径")
    parser.add_argument("--timestamp", type=int, default=0, help="LastUpdate Unix 时间戳（0 表示使用当前时间）")
    args = parser.parse_args()

    src = load_json(Path(args.manifest))
    if isinstance(src, list):
        if len(src) != 1:
            raise ValueError(f"期望清单仅包含 1 个条目，实际为 {len(src)}")
        entry = dict(src[0])
    else:
        entry = dict(src)

    entry["DownloadLinkInstall"] = args.download_url
    entry["DownloadLinkUpdate"] = args.download_url
    entry["LastUpdate"] = args.timestamp if args.timestamp > 0 else int(time.time())
    if args.repo_url:
        entry["RepoUrl"] = args.repo_url
    if args.icon_url:
        entry["IconUrl"] = args.icon_url
    if args.changelog:
        entry["Changelog"] = args.changelog
    entry.setdefault("IsHide", False)
    entry.setdefault("IsTestingExclusive", False)

    missing = REQUIRED_FIELDS - entry.keys()
    if missing:
        raise ValueError(f"缺少必填字段: {sorted(missing)}")

    out_path = Path(args.output)
    items = load_json(out_path) if out_path.exists() else []
    by_key = {(item["InternalName"], item["DalamudApiLevel"]): item for item in items}
    by_key[(entry["InternalName"], entry["DalamudApiLevel"])] = entry

    result = sorted(by_key.values(), key=lambda x: x["InternalName"].lower())
    out_path.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"Updated {entry['InternalName']} v{entry['AssemblyVersion']} -> {out_path}")


if __name__ == "__main__":
    main()
