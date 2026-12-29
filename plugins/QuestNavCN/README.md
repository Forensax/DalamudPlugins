# QuestNav CN · 任务导航

国服《最终幻想 XIV》卫月插件。按任务列表顺序查找当前地图的目标，交给 Navex 寻路，到达设定距离后停止。对话、接取、提交和剧情播放均由玩家操作。

## 安装

需要国服卫月 API 15 和已启用的 [Navex](https://github.com/AtmoOmen/Navex)。在 AtmoOmen 插件源中搜索「Navex」即可安装。本版按国服卫月 15.0.4.2 构建，使用 Navex 的计划接口和地面位置查询接口。

1. 在卫月设置的自定义插件仓库中添加下方地址。
2. 打开 `/xlplugins`，搜索「任务导航」并安装。

```text
https://raw.githubusercontent.com/Forensax/DalamudPlugins/main/pluginmaster.json
```

## 使用

| 指令 | 功能 |
| --- | --- |
| `/qnav` 或 `/qnav quest` | 前往当前地图的任务目标 |
| `/qnav next` | 按游戏标记顺序循环切换同一任务的搜索圈 |
| `/qnav flag` | 前往当前地图的旗标 |
| `/qnav stop` | 停止导航 |
| `/qnav config` | 打开中文设置 |

按追踪列表顺序选择任务，优先定位当前未完成的步骤；若排在前面的任务位于其他地图，会自动跳过并继续匹配当前地图的其他追踪任务（含支线）。若当前地图仍无匹配目标，会停止并提示换区或手动放置旗标使用 `/qnav flag`。

橙色虚线圈任务使用 `/qnav` 前往距离最近的圆心附近。使用 `/qnav next` 切换搜索圈，首次使用从最近的圈开始。抵达后需自行寻找目标并交互。

默认停止距离为 3，可在 1 到 10 之间调整。卡住时默认重试一次。自动上坐骑（可选随机坐骑或搜索指定已解锁坐骑）、飞行以及冲刺或速行可在设置里按需开启。飞行需要在当前区域解锁，并处于骑乘状态。进入战斗、切换地图或开始剧情时自动停止。

## 构建

使用 .NET 10 SDK，将 `DALAMUD_HOME` 指向国服卫月 API 15 的程序集目录。

```powershell
dotnet build -c Release
```

安装包位于 `bin/Release/QuestNavCN/latest.zip`。
