# QuestNav CN · 任务导航

国服《最终幻想 XIV》卫月插件。按任务列表顺序查找当前地图的目标，交给 vnavmesh 寻路，到达设定距离后停止。对话、接取、提交和剧情播放均由玩家操作。

## 安装

需要国服卫月 API 15 和已启用的 [vnavmesh CN](https://github.com/AtmoOmen/ffxiv_navmesh-cn)。本版按本机卫月 15.0.4.2 和 vnavmesh CN 0.9.5.0 的接口构建。

1. 在卫月设置的自定义插件仓库中添加下方地址。
2. 打开 `/xlplugins`，搜索「任务导航」并安装。

```text
https://raw.githubusercontent.com/Forensax/QuestNavCN/main/repo.json
```

## 使用

| 指令 | 功能 |
| --- | --- |
| `/qnav` 或 `/qnav quest` | 前往当前地图的任务目标 |
| `/qnav flag` | 前往当前地图的旗标 |
| `/qnav stop` | 停止导航 |
| `/qnav config` | 打开中文设置 |

优先使用任务列表中可定位的未完成目标。找不到可定位目标时，尝试前往附近带任务标记的可选中 NPC 或物体。目标在其他地图时，先手动换区。对于范围型目标、换层目标或无法定位的任务，可以在当前位置所在地图手动放置旗标。

默认停止距离为 3，可在 1 到 10 之间调整。卡住时默认重试一次。自动使用随机坐骑、飞行以及冲刺或速行可在设置里按需开启。飞行需要在当前区域解锁，并处于骑乘状态。进入战斗、切换地图或开始剧情时自动停止。

## 构建

使用 .NET 10 SDK，将 `DALAMUD_HOME` 指向国服卫月 API 15 的程序集目录。

```powershell
dotnet build -c Release
```

安装包位于 `bin/Release/QuestNavCN/latest.zip`。当前为预览版，已完成构建和安装包检查，游戏内导航尚待实测。
