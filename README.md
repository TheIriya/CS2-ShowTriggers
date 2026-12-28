# CS2-ShowTriggers

TheIriya 编写的 CounterStrikeSharp 插件，直接读取服务器中触发器、Clip、按钮和可破坏物的碰撞范围，用不同颜色的线框常驻显示。每张地图都使用同一个 DLL。

## 快速开始

每次换图后总开关关闭，禁用实体的显示方式恢复为灰色。管理员在游戏聊天中输入 `!st all on`，即可开启默认六类实体。需要减少常驻线条时可以先开省帧模式。

```text
!st lite on
!st all on
```

输入 `!st lite off` 切回完整外框。输入 `!st all off` 关闭全部类别。省帧模式和亮度设置在换图后保留到插件重新加载。

## 命令

所有命令（包括查询、测试和诊断）仅限游戏内持有 `@css/generic` 权限的管理员执行。服务器控制台和 RCON 无玩家身份，命令会被拒绝。聊天回复、提取进度和绘制结果只发给执行者，线框对所有玩家可见。聊天里 `!st` 和 `!showtriggers` 等效，游戏客户端控制台使用 `css_st` 或 `css_showtriggers`。按 CounterStrikeSharp 默认设置，使用 `/st` 可以隐藏命令输入本身。

- `!st <all 或类别> [on/off]` 控制一组或单个类别。省略 `on/off` 时切换。例如 `!st once`、`!st hurt off`、`!st playerclip on`。`break` 是 `breakable` 的别名。总开关关闭时，单独开启一个类别会立即启动显示并只选中该类别。原有 `!showtriggers_type` 仍可用。
- `!st all on` 开启 hurt、teleport、push、clip、button 和 breakable。`!st all off` 关闭总开关和全部类别。
- `!st [on/off]` 控制总开关并保留类别设置。省略参数时切换。没有选中任何类别时，开启总开关会恢复默认六类。
- `!st disabled gray` 灰色显示已禁用的实体，启用后恢复原色。
- `!st disabled hide` 隐藏已禁用的实体，启用后优先补画。
- `!st brightness <1-8>` 调节 Beam 的 HDR 亮度倍率和线宽，默认倍率 3、线宽 1.5。暗图可试 `!st brightness 6`。倍率 1 对应线宽 1。实际亮度受客户端渲染和场景曝光影响。
- `!st lite [on/off]` 切换省帧模式。可以在开启显示前设置，也可以在显示中切换。
- `!st r [数值]` 查询或调整绘制半径，默认 2000 游戏单位。`!st r 0` 绘制全图，`!st r 2000` 恢复默认半径。也可以使用 `!st radius`。设置在换图后保留到插件重新加载。
- `!st status` 查看模式、各类别有效外框数、当前 beam 数、待处理量、无效范围和创建失败数。
- `css_showtriggers_test` 在执行者面前创建 10 秒洋红色测试线，用来检查客户端 beam 渲染。
- `css_showtriggers_near [半径]` 列出附近最多 10 个实体的编号、类别、距离、外框尺寸和边数。默认半径为 800。
- `css_showtriggers_clip_extract [WorkshopID]` 后台重新解析当前地图的 VPK。执行者会收到彩色的进度、耗时和结果提示。用 `css_showtriggers status` 可随时查看当前阶段和绘制数量。

## 颜色

| 类别 | 颜色 |
| --- | --- |
| `multiple` | 绿 |
| `once` | 黄绿 |
| `teleport` | 蓝 |
| `clip`、`playerclip`、`npcclip` 等 | 紫 |
| `push` | 绿 |
| `hurt` | 红 |
| `button` | 青 |
| `breakable` 或 `break` | 橙 |
| `gravity` | 黄 |
| `invisible` | 白 |
| `other` | 白 |

## 显示范围和性能

开启显示后，正半径会合并所有在场玩家的范围。任一玩家距实体碰撞框或静态 Clip 线段不超过设定半径时，线框加入绘制。重叠范围只绘制一次，离开所有玩家范围时自动移除。设为 0 时，直接绘制全图内已开启类别的线框。

默认每个实体画一个 12 条边的完整包围盒。省帧模式只画面积最大的一个面，每个实体 4 条边。打开时立即绘制第一批，后续每 0.05 秒最多新建 24 条线。实体每 0.1 秒更新位置、旋转和绘制范围，静态 Clip 的绘制范围每 0.2 秒更新。新回合会按当前开关重新扫描实体。

插件每个服务器 tick 检查已跟踪实体的禁用状态。常用触发器、两种实体 Clip 和 `func_brush` 按引擎的禁用标记处理。按钮包括 `func_button`、`func_rot_button`、`func_physical_button` 和 `momentary_rot_button`，锁定时也按禁用处理。`wait=-1` 的一次性按钮在按下后按禁用处理，复位后恢复原色。`func_breakable` 按存活状态处理。实体被 `Kill` 移除时会取消待画任务，并优先清理已有线框。`invisible` 覆盖 `func_brush` 和 `func_rotating`。

包围盒来自运行时的 `Collision.Mins` 和 `Collision.Maxs`。斜面、弧形和多个分离区域共用一个实体时，外框可能包含实际触发范围以外的空间。读取不到有效范围的实体会跳过，范围恢复后自动补画。

`clip` 显示有有效碰撞边界的 `func_clip*` 和 `trigger_*clip*` 实体。安装静态 Clip 提取器后，同一个开关也显示地图世界碰撞中的 Clip。

## 服务器端静态 Clip

按服务器系统选择 `CS2-ShowTriggers-Clip-linux-x64.zip` 或 `CS2-ShowTriggers-Clip-win-x64.zip`，解压到 `game/csgo/addons/counterstrikesharp/plugins/`。提取器放在插件目录下的 `clip-extractor/`，安装包包含它所需的 .NET 运行时。Linux 上若解压工具清除了执行权限，给 `clip-extractor/CS2-ShowTriggers-ClipExtractor` 加上执行权限。

换图时后台定位服务器已有的 VPK 并自动提取。每张地图的 JSON 保存在插件目录的 `clip-cache/`，地图包和提取器版本相同就复用缓存。提取器支持直接地图 VPK 和含内层地图 VPK 的 Workshop 分包。特殊部署可设置服务器进程的 `CS2_SHOWTRIGGERS_MAP_VPK` 环境变量，例如 `/srv/maps/{map}.vpk`。常规部署一次安装即可覆盖后续换图。

管理员用 `!st clip on` 显示所有 Clip，或用 `!st playerclip on` 单独开启 `playerclip`。`npcclip`、`csgo_grenadeclip`、`navclip` 等可用相同语法。在所有 Clip 已开启时，也可以用 `!st npcclip off` 去掉该类型。只要一条静态边属于任一选中的类型，就会保留并只绘制一次。

当前地图的静态数据尚未就绪时，开启命令会读取缓存或启动 VPK 提取。分批绘制结束后，执行者会收到实际绘制数量、耗时和失败原因（如有）。可再次执行开启命令重试提取，也可用 `!showtriggers_clip_extract` 跳过缓存强制刷新。换图后显示开关默认关闭。

地图名重复时，插件会优先核对地图路径中的 Workshop ID 或服务器报告的挂载项目。若仍无法唯一确定，状态会列出候选 ID。管理员可执行 `!showtriggers_clip_extract <WorkshopID>` 选择当前地图的版本，提取成功后本次地图内会复用这个选择。

提取器使用 Source 2 Viewer 的 ValveResourceFormat 解析库读取世界碰撞网格和凸体。JSON 按编译后的碰撞标记保存线段类型，例如 `playerclip`、`npcclip`、`csgo_grenadeclip` 和 `navclip`。编译结果未保留 Clip 标记的碰撞无法按原始材质归类。

开启 `clip` 后，只为当前绘制范围内的静态 Clip 按批创建 Beam。省帧模式只简化实体外框。Beam 会占用网络实体槽位，插件会为游戏实体保留 256 个槽位。如果范围内的 Clip 线段超出容量，`!st status` 会说明原因。

## 构建和安装

从 [Releases](https://github.com/TheIriya/CS2-ShowTriggers/releases) 或 [Actions](https://github.com/TheIriya/CS2-ShowTriggers/actions/workflows/build.yml) 下载所需安装包，解压到服务器的 `game/csgo/addons/counterstrikesharp/plugins/`，然后重新加载插件或重启服务器。`CS2-ShowTriggers.zip` 是单 DLL 版。安装后的插件文件为 `plugins/CS2-ShowTriggers/CS2-ShowTriggers.dll`。

本地构建使用 .NET 8 和 CounterStrikeSharp.API 1.0.368。在仓库根目录执行 `dotnet build -c Release`，生成的插件位于 `bin/Release/net8.0/CS2-ShowTriggers.dll`。项目只编译 `src/` 下的 C# 源码。构建目录 `bin/`、`obj/` 和打包目录 `artifacts/` 由 Git 忽略。

## 自动构建与发布

每次推送、提交拉取请求或手动运行工作流时，GitHub Actions 都会构建并检查安装包。辅助提取器项目位于 `tools/ClipExtractor/`，使用 .NET 10 和 ValveResourceFormat。

发布新版本时，同步更新 `CS2-ShowTriggers.csproj` 中的 `Version` 和插件中的 `ModuleVersion`，然后把提交推送到 `main`。安装包构建成功后，Actions 会读取项目版本，在这次构建的提交上创建相应的标签（例如 `v1.5.4`），并将三个安装包上传到 GitHub Releases。已有标签指向其他提交时，会跳过该版本的发布。重跑同一提交会补传缺少的安装包。手动推送与项目版本匹配的标签也可以发布。
