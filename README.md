# DalamudPlugins

FF14 卫月（Dalamud API 15）插件统一维护仓库。

## 订阅地址

在 XIVLauncher「自定义插件仓库」中添加以下链接即可获取全部插件：

```text
https://raw.githubusercontent.com/Forensax/DalamudPlugins/main/pluginmaster.json
```

## 收录插件

| 插件 | 目录 | 当前版本 | Tag 前缀 | 说明 |
| :--- | :--- | :--- | :--- | :--- |
| 城内以太之晶 (`CityAether`) | `plugins/CityAether` | `1.2.0.0` | `city-aether/v*` | 依赖 Navex，自动寻路并开启城内以太之晶或野外风脉泉 |
| 任务导航 (`QuestNavCN`) | `plugins/QuestNavCN` | `0.2.1.0` | `quest-nav/v*` | 依赖 Navex，一键前往当前地图任务目标或旗标 |
| NPC 导航 (`NpcNavigator`) | `plugins/NpcNavigator` | `0.1.10.0` | `npc-navigator/v*` | 依赖 Navex，查看并搜索当前地图 NPC 与互动点并自动寻路 |

## 目录结构

```text
DalamudPlugins/
├── Directory.Build.props        # 统一构建属性
├── DalamudPlugins.slnx          # 统一解决方案
├── plugins.json                 # 插件元信息与 Tag/包名映射
├── pluginmaster.json            # 唯一订阅清单
├── plugins/                     # 各插件源码（经 git subtree 合入，保留完整历史）
├── shared/
│   └── Navex/                   # 三个插件共用的 Navex IPC 封装（Shared Source，无额外 DLL）
├── scripts/
│   ├── build-release.ps1        # 本地构建与打包脚本（使用项目隔离工具与缓存）
│   └── update-manifest.py       # 更新并校验 pluginmaster.json
└── .github/workflows/
    └── release.yml              # 按 <slug>/v<version> 自动构建发布并更新清单
```

## 本地构建

```powershell
# 构建全部插件（Release）
.\scripts\build-release.ps1

# 仅构建指定插件
.\scripts\build-release.ps1 -Plugin npc-navigator
```

脚本优先使用项目内的 `.tools\dotnet\dotnet.exe` 与 `.cache\`，自动探测 `XIVLauncherCN` / `XIVLauncher` 的 Dalamud Hooks 目录，产物输出到 `dist\<InternalName>\<ZipName>`。

## 发版流程

1. 修改对应插件的版本号（`.csproj` 中的 `<Version>`）。
2. 推送带前缀的 Tag，例如：

```powershell
git tag npc-navigator/v0.1.5.0
git push origin npc-navigator/v0.1.5.0
```

GitHub Actions 会自动编译打包、创建 Release 并更新 `pluginmaster.json`。也可以在 Actions 页面手动触发 `Release Plugin`。
