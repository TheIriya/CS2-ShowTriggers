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

`clip` 显示有有效碰撞边界的 `func_clip*` 和 `trigger_*clip*` 实体。烘焙到世界碰撞中的静态 Player Clip 没有独立实体，无法逐块显示。

## 构建和安装

从 [Releases](https://github.com/TheIriya/CS2-ShowTriggers/releases) 或 [Actions](https://github.com/TheIriya/CS2-ShowTriggers/actions/workflows/build.yml) 下载 `CS2-ShowTriggers.zip`，解压到服务器的 `game/csgo/addons/counterstrikesharp/plugins/`，然后重新加载插件或重启服务器。安装后的文件路径为 `plugins/CS2-ShowTriggers/CS2-ShowTriggers.dll`。

本地构建使用 .NET 8 和 CounterStrikeSharp.API 1.0.368。在仓库根目录执行 `dotnet build -c Release`，生成的插件位于 `bin/Release/net8.0/CS2-ShowTriggers.dll`。项目只编译 `src/` 下的 C# 源码。构建目录 `bin/`、`obj/` 和打包目录 `artifacts/` 由 Git 忽略。

## 自动构建与发布

每次推送、提交拉取请求或手动运行工作流时，GitHub Actions 都会构建并检查 ZIP。压缩包只包含插件目录和 DLL。

发布新版本时，同步更新项目文件中的 `Version` 和插件中的 `ModuleVersion`，提交后推送对应的 `v` 前缀标签，例如 `v1.4.0`。工作流会核对标签与项目版本，匹配后将安装包上传至 GitHub Releases。重复运行会保留已发布的同名安装包。
