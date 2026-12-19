# 城内以太之晶

适用于国服卫月 API 15，依赖 vnavmesh。已按 vnavmesh CN 0.9.5.0 的 IPC 编译。

## 卫月安装

1. 输入 `/xlsettings`，在「实验性功能」的第三方插件仓库中添加以下地址，勾选启用并保存。

   ```text
   https://raw.githubusercontent.com/Forensax/CityAether/master/repo.json
   ```

2. 输入 `/xlplugins`，搜索「城内以太之晶」并安装，确认 vnavmesh 已启用。
3. 在城内输入 `/cityaether list` 查看进度。若已加载开发版，请先停用开发版，避免重复加载。

| 命令 | 操作 |
| --- | --- |
| /cityaether list | 查看本城各区未开启的晶体 |
| /cityaether | 从当前分区开始，依次前往最近的未开启晶体 |
| /cityaether stop | 取消计算并停止本插件发起的移动 |

按客户端的城内传送网识别晶体，跳过主水晶、飞艇坪等单向目的地。不会在城市间传送。三大主城和伊修加德会尝试走通道切换分区。金碟游乐场与陆行鸟广场之间需自行换区并再次启动。剧情限制、楼层、电梯或导航网格可能影响可达性。卡住或共鸣超时会跳过该点，重新运行可重试。需要确认的游戏对话请自行处理。

请在角色空闲、下坐骑时启动。运行中请勿同时使用其他自动移动插件。第三方自动化有账号风险。

## 构建

使用 .NET 10 SDK，将环境变量 DALAMUD_HOME 设为国服卫月 API 15 程序集所在目录，执行 `dotnet build -c Release`。
