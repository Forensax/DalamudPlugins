# NpcNavigator · NPC 导航

《最终幻想 XIV》国服卫月插件，用于查看附近与当前地图上的 NPC，支持名称搜索、一键选中，以及调用 [Navex](https://github.com/AtmoOmen/Navex) 自动寻路前往。

## 安装

依赖国服卫月 API 15 与已启用的 **Navex** 插件（AtmoOmen 源：`https://plugins.atmoomen.top/pluginmaster.json`）。

1. 在卫月设置 → 实验性功能 / 插件仓库中，添加自定义仓库地址：
   ```text
   https://raw.githubusercontent.com/Forensax/NpcNavigator/main/repo.json
   ```
2. 打开 `/xlplugins`，搜索「NPC 导航」并安装。

## 使用

| 指令 | 说明 |
| --- | --- |
| `/npcnav` | 打开或关闭 NPC 导航窗口 |
| `/npcnav go <名称>` | 搜索并自动寻路至最近的匹配 NPC |
| `/npcnav stop` | 停止当前导航 |
| `/npcnav config` | 打开设置标签页 |

### 界面功能

- **附近 NPC**：实时扫描当前已加载的 NPC，按距离排序，支持「选中」与「寻路」。
- **本地图**：读取游戏地图静态数据，列出当前地图全部 NPC（含超出加载范围的 NPC）及其坐标，接近后自动关联实体以支持选中。
- **设置**：支持配置寻路模式（混合 / 仅地面 / 仅飞行）、停止距离、筛选条件、到达后自动选中与聊天框提示。

## 构建

需要 .NET 10 SDK，并将 `DALAMUD_HOME` 指向国服卫月 API 15 程序集目录：

```powershell
dotnet build -c Release
```

构建产物位于 `bin/Release/NpcNavigator/latest.zip`。
