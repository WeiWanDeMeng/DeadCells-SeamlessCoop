# 死亡细胞 · 无缝联机

和 Steam 好友组成 **2–6 人**的小队，带上各自的存档，从囚者的牢房一起出发。你们可以在同一关里分头找图纸、替队友挑装备，再到出口会合。

**[下载 1.7.2 完整包](https://github.com/WeiWanDeMeng/DeadCells-SeamlessCoop/releases/download/v1.7.2/SeamlessCoop-1.7.2-win-x64.zip)** · [SHA-256 校验文件](https://github.com/WeiWanDeMeng/DeadCells-SeamlessCoop/releases/download/v1.7.2/SeamlessCoop-1.7.2-win-x64.zip.sha256) · [中文操作说明](QuickStart.txt)

适用于 Windows x64 的 Steam 版《死亡细胞》，游戏版本为 build `23762174`。

## 多人玩法

### 不同进度的玩家如何组队

本局难度和涉及世界进度的剧情分支以房主为准。队友保留自己的能力，还可以借用房主的移动符文，走部分由房主解锁的路线。

| 内容 | 联机规则 |
| --- | --- |
| 符文与剧情 | 借用的符文和通路仅在本局生效。一起取得的新符文、共同推进的主要剧情会记入各自的联机存档。 |
| 装备图纸 | 一人捡到，全队携带。成功交付后，每个人都能在收藏家处投资。交付前团灭，图纸会丢失。 |
| 细胞与解锁 | 每个人自己决定怎么花细胞。投资进度单独保存，谁投满，谁永久解锁。 |

### 把合适的装备留给队友

宝箱、商店和怪物掉落的随机装备按玩家独立生成。**从身上换下或丢出的装备**，同一关的队友都能捡，每件只有一份。

比如，你开出一把适合队友的弓，可以先捡起，再换下来或从背包丢出。弓的等级和词条会保留。即使队友还没永久解锁这把弓，也能在本局使用。

### 队友倒地，救人还是留血瓶

- **就地救援**　靠近队友并按住交互键，花自己的一口血瓶把队友救起来。
- **带队过关**　如果出口就在眼前，所有存活队员可以在同一出口确认过关。倒地队友会在下一关以一半生命复活，省下这口血瓶。

等待救援时可以跨房间观战。击败最终 BOSS 后，倒地队友也会起身参与结局。跳过结局和手动重开都需要全员同意，倒地的玩家也有一票。

### 人数如何影响战斗

每多一名玩家，普通怪和精英怪增加原版血量的 **80%**，BOSS 增加 **150%**。敌人攻击力保持不变。

| 相对单人模式的血量 | 2 人 | 3 人 | 4 人 | 5 人 | 6 人 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 普通怪与精英怪 | 1.8 倍 | 2.6 倍 | 3.4 倍 | 4.2 倍 | 5 倍 |
| BOSS | 2.5 倍 | 4 倍 | 5.5 倍 | 7 倍 | 8.5 倍 |

敌人会根据距离和近期受到的伤害选择目标。BOSS 追击同一名玩家越久，越容易被其他队员吸引。队友可以趁机上前接手，让受伤的玩家退开喝血瓶。

## 安装与开局

1. 每人安装相同版本的游戏和 MOD，建议启用相同的 DLC。下载上方的完整包，退出游戏后，把整个 `SeamlessCoop` 文件夹解压到 `Dead Cells` 目录。更新时替换旧的 `SeamlessCoop` 文件夹，保留 `save\SeamlessSave`。
2. 各自登录 Steam，与房主互加好友并启用 Steam 游戏内界面。双击 `Dead Cells\SeamlessCoop\PlayCoop.exe` 启动，首次出现 DCCM 提示时按空格继续。
3. 房主在「多人游戏」中选择「创建好友房间」，邀请 Steam 好友。队友在联机版主菜单接受邀请，也可以用房间号加入。各自选档并准备后，房主点击「开始合作」。

**每次组队都从第一关开新局。** 开局后房间锁定，暂不支持中途加入或跨会话续玩同一局。

### 存档与成就

首次在房间内选中原版存档所在的栏位时，MOD 会自动导入一份副本。联机进度单独保存在 `save\SeamlessSave`，不回写原版 Steam 云存档。想独自继续积累联机进度，可以从 `PlayCoop.exe` 启动单人游戏。从 Steam 库正常启动则使用原版存档。

Steam 成就默认开启，每人可在「多人游戏」中单独切换。完整替换安装包后，开关恢复默认。每日挑战排行榜保持关闭。

## 从源码构建

在 Windows 上用 PowerShell 7 进入项目根目录运行以下命令。

```powershell
& ./build/Bootstrap.ps1
& ./build/Pack.ps1
& ./.work/dotnet/dotnet.exe test tests -c Release
```

[构建准备脚本](build/Bootstrap.ps1) 下载并校验 .NET SDK 11.0.101 和 DCCM v35.16.4。[打包脚本](build/Pack.ps1) 在 `dist` 目录生成完整包和 SHA-256 校验文件。

## 来源与许可

这是玩家制作的非官方 MOD，需要另行安装 Steam 版《死亡细胞》。游戏与商标归各自权利人所有。

- 本项目新增代码采用 [MIT 许可证](LICENSE)。
- [同步模块](src/Sync)、部分测试和翻译资源改编自 [DeadCellsMultiplayerMod](https://github.com/vaiserYT/DeadCellsMultiplayerMod/tree/10d895ba389368f57e496b0b6ec7a9c06dd91984)，保留[上游 MIT 许可和版权声明](licenses/Sync-MIT.txt)。
- MOD 使用 [Dead Cells Core Modding](https://github.com/dead-cells-core-modding/core/releases/tag/v35.16.4) 加载。其他组件见[第三方来源和许可](licenses/Sources.txt)。
