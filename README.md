# CS2-ShowTriggers

TheIriya 编写的 CounterStrikeSharp 插件，直接读取服务器中触发器、Clip、按钮和可破坏物的碰撞范围，用不同颜色的线框常驻显示。每张地图都使用同一个 DLL。

## 快速开始

每次换图后总开关关闭，禁用实体的显示方式恢复为灰色。管理员在游戏聊天中输入 `!showtriggers all on`，即可开启默认六类实体。需要减少常驻线条时可以先开省帧模式。

```text
!showtriggers lite on
!showtriggers all on
```

输入 `!showtriggers lite off` 切回完整外框。输入 `!showtriggers all off` 关闭全部类别。省帧模式和亮度设置在换图后保留到插件重新加载。

## 命令

所有命令（包括查询、测试和诊断）仅限游戏内持有 `@css/generic` 权限的管理员执行。服务器控制台和 RCON 无玩家身份，命令会被拒绝。开启后所有玩家都能看到线框。聊天命令以 `!` 开头，游戏客户端控制台命令以 `css_` 开头。

- `css_showtriggers [on|off|toggle]` 控制总开关，保留各类别设置。省略参数时切换状态。没有选中任何类别时，开启总开关会恢复默认六类。
- `css_showtriggers all [on|off|toggle]` 开启时选择 hurt、teleport、push、clip、button 和 breakable，关闭时关闭总开关和全部类别。
- `css_showtriggers disabled gray` 灰色显示已禁用的实体，启用后恢复原色。
- `css_showtriggers disabled hide` 隐藏已禁用的实体，启用后优先补画。
- `css_showtriggers brightness <1-8>` 调节 Beam 的 HDR 亮度倍率和线宽，默认倍率 3、线宽 1.5。暗图可试 `!showtriggers brightness 6`。倍率 1 对应线宽 1。实际亮度受客户端渲染和场景曝光影响。
- `css_showtriggers lite [on|off|toggle]` 切换省帧模式。可以在开启显示前设置，也可以在显示中切换。
- `css_showtriggers status` 查看模式、各类别有效外框数、当前 beam 数、待处理量、无效范围和创建失败数。
- `css_showtriggers_type <类别> <on|off|toggle>` 单独控制下表中的某一类。`break` 是 `breakable` 的别名，例如 `!showtriggers_type break off`。总开关关闭时，单独开启一个类别会立即启动显示并只选中该类别。
- `css_showtriggers_test` 在执行者面前创建 10 秒洋红色测试线，用来检查客户端 beam 渲染。
- `css_showtriggers_near [半径]` 列出附近最多 10 个实体的编号、类别、距离、外框尺寸和边数。默认半径为 800。
- `css_showtriggers_clip_extract [WorkshopID]` 后台重新解析当前地图的 VPK。执行者会收到彩色的进度、耗时和结果提示。用 `css_showtriggers status` 可随时查看当前阶段和绘制数量。

## 颜色

| 类别 | 颜色 |
| --- | --- |
| `multiple` | 绿 |
| `once` | 黄绿 |
| `teleport` | 蓝 |
| `clip` | 紫 |
| `push` | 绿 |
| `hurt` | 红 |
| `button` | 青 |
| `breakable` 或 `break` | 橙 |
| `gravity` | 黄 |
| `invisible` | 白 |
| `other` | 白 |

## 显示范围和性能

默认每个实体画一个 12 条边的完整包围盒。省帧模式只画面积最大的一个面，每个实体 4 条边。打开时立即绘制第一批，优先显示玩家附近的实体，后续每 0.05 秒最多新建 24 条线。每 0.1 秒检查一次位置、旋转和碰撞范围，只更新发生变化的外框。新回合会按当前开关重新扫描实体。

插件每个服务器 tick 检查已跟踪实体的禁用状态。常用触发器、两种实体 Clip 和 `func_brush` 按引擎的禁用标记处理。按钮包括 `func_button`、`func_rot_button`、`func_physical_button` 和 `momentary_rot_button`，锁定时也按禁用处理。`func_breakable` 没有统一的禁用标记，按存活状态处理，实体被移除后清理线框。`invisible` 覆盖 `func_brush` 和 `func_rotating`。

包围盒来自运行时的 `Collision.Mins` 和 `Collision.Maxs`。斜面、弧形和多个分离区域共用一个实体时，外框可能包含实际触发范围以外的空间。读取不到有效范围的实体会跳过，范围恢复后自动补画。

`clip` 显示有有效碰撞边界的 `func_clip*` 和 `trigger_*clip*` 实体。安装静态 Clip 提取器后，同一个开关也显示地图世界碰撞中的 Clip。

## 服务器端静态 Clip

按服务器系统选择 `CS2-ShowTriggers-Clip-linux-x64.zip` 或 `CS2-ShowTriggers-Clip-win-x64.zip`，解压到 `game/csgo/addons/counterstrikesharp/plugins/`。提取器放在插件目录下的 `clip-extractor/`，安装包包含它所需的 .NET 运行时。Linux 上若解压工具清除了执行权限，给 `clip-extractor/CS2-ShowTriggers-ClipExtractor` 加上执行权限。

换图时后台定位服务器已有的 VPK 并自动提取。每张地图的 JSON 保存在插件目录的 `clip-cache/`，地图包和提取器版本相同就复用缓存。提取器支持直接地图 VPK 和含内层地图 VPK 的 Workshop 分包。特殊部署可设置服务器进程的 `CS2_SHOWTRIGGERS_MAP_VPK` 环境变量，例如 `/srv/maps/{map}.vpk`。常规部署一次安装即可覆盖后续换图。

管理员用 `!showtriggers_type clip on` 绘制，或用 `!showtriggers all on` 随其他默认类别一起开启。当前地图的静态数据尚未就绪时，开启命令会读取缓存或启动 VPK 提取，并向执行者返回进度。可再次执行开启命令重试，也可用 `!showtriggers_clip_extract` 跳过缓存强制刷新。换图后显示开关默认关闭。

地图名重复时，插件会优先核对地图路径中的 Workshop ID 或服务器报告的挂载项目。若仍无法唯一确定，状态会列出候选 ID。管理员可执行 `!showtriggers_clip_extract <WorkshopID>` 选择当前地图的版本，提取成功后本次地图内会复用这个选择。

提取器使用 Source 2 Viewer 的 ValveResourceFormat 解析库读取世界碰撞网格和凸体。JSON 按编译后的碰撞标记保存线段类型，例如 `playerclip`、`npcclip`、`csgo_grenadeclip` 和 `navclip`。编译结果未保留 Clip 标记的碰撞无法按原始材质归类。

开启 `clip` 后，全图静态 Clip 按批绘制并保留到关闭或换图。省帧模式只简化实体外框。全图 Beam 会占用网络实体槽位，大图可能降低 FPS。插件会为游戏实体保留 256 个槽位。如果全图线段放不下，`!showtriggers status` 会显示绘制停止的原因。

## 构建和安装

从 [Releases](https://github.com/TheIriya/CS2-ShowTriggers/releases) 或 [Actions](https://github.com/TheIriya/CS2-ShowTriggers/actions/workflows/build.yml) 下载所需安装包，解压到服务器的 `game/csgo/addons/counterstrikesharp/plugins/`，然后重新加载插件或重启服务器。`CS2-ShowTriggers.zip` 是单 DLL 版。安装后的插件文件为 `plugins/CS2-ShowTriggers/CS2-ShowTriggers.dll`。

本地构建使用 .NET 8 和 CounterStrikeSharp.API 1.0.368。在仓库根目录执行 `dotnet build -c Release`，生成的插件位于 `bin/Release/net8.0/CS2-ShowTriggers.dll`。项目只编译 `src/` 下的 C# 源码。构建目录 `bin/`、`obj/` 和打包目录 `artifacts/` 由 Git 忽略。

## 自动构建与发布

每次推送、提交拉取请求或手动运行工作流时，GitHub Actions 都会构建并检查安装包。辅助提取器项目位于 `tools/ClipExtractor/`，使用 .NET 10 和 ValveResourceFormat。

发布新版本时，同步更新 `CS2-ShowTriggers.csproj` 中的 `Version` 和插件中的 `ModuleVersion`，然后把提交推送到 `main`。安装包构建成功后，Actions 会读取项目版本，在这次构建的提交上创建相应的标签（例如 `v1.5.4`），并将三个安装包上传到 GitHub Releases。已有标签指向其他提交时，会跳过该版本的发布。重跑同一提交会补传缺少的安装包。手动推送与项目版本匹配的标签也可以发布。
