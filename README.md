# 死亡细胞 · 无缝联机

**简体中文** · [English](#dead-cells--seamless-co-op)　｜　[安装与开局](#安装与开局) · [多人玩法](#多人玩法) · [掉线重连与续玩](#掉线重连与续玩) · [从源码构建](#从源码构建) · [来源与许可](#来源与许可)

和 Steam 好友组成 **2–6 人**的小队，带上各自的存档，从被囚者的牢房一起出发。你们可以在同一关里分头找图纸、替队友挑装备，再到出口会合。掉线的队友可以回来，没打完的一局也能留到下次继续。

**本 MOD 仅支持 Steam 版《死亡细胞》（Windows x64）。** 当前适配的游戏版本为 build `23762174`。

**[Steam 创意工坊订阅](https://steamcommunity.com/sharedfiles/filedetails/?id=3861553814)** · **[下载 2.1.5 完整包](https://github.com/WeiWanDeMeng/DeadCells-SeamlessCoop/releases/download/v2.1.5/SeamlessCoop-2.1.5-win-x64.zip)** · [SHA-256 校验文件](https://github.com/WeiWanDeMeng/DeadCells-SeamlessCoop/releases/download/v2.1.5/SeamlessCoop-2.1.5-win-x64.zip.sha256) · [中文操作说明](QuickStart.txt)

## 安装与开局

**工坊版和 GitHub 完整包可以混用。** 全队使用相同的游戏和 MOD 版本，建议启用相同的 DLC。每人任选一种安装方式，两种都内置 DCCM 35.16.4，无需另订阅框架或替换游戏文件。

| 安装方式 | 首次启动 | 更新 |
| --- | --- | --- |
| [Steam 创意工坊](https://steamcommunity.com/sharedfiles/filedetails/?id=3861553814) | 订阅并等下载完成。在 Steam 库右键《死亡细胞》→ 管理 → 浏览本地文件。从游戏目录向上两级到 `steamapps`，打开 `workshop\content\588650\3861553814\PlayCoop.exe`。 | Steam 管理下载，更新完成后再启动。 |
| GitHub 完整包 | 退出游戏，将整个 `SeamlessCoop` 文件夹解压到游戏目录，打开 `Dead Cells\SeamlessCoop\PlayCoop.exe`。 | 退出后完整替换旧的 `SeamlessCoop` 文件夹，保留 `save\SeamlessSave`。 |

两种安装方式首次启动时都可以选择创建桌面快捷方式。**联机界面跟随游戏语言，启动器跟随 Windows 显示语言。** 两者均支持中文、英语和俄语，其他语言显示英语。

1. 各自登录 Steam，与房主互加好友并启用 Steam 游戏内界面。
2. 通过所选版本的 `PlayCoop.exe` 启动，首次出现 DCCM 提示时按空格继续。直接从 Steam 库启动游戏仍可游玩原版。
3. 房主在「多人游戏」中选择「创建好友房间」，邀请 Steam 好友。队友在联机版主菜单接受邀请。若用房间号加入，房主点「复制房间号」并发给队友。队友复制后点「多人游戏」→「加入好友」→「从剪贴板加入」。
4. **新开一局**时，房主可以先确认[辅助模式](#辅助模式跟随谁)和房间里的[敌人血量加成](#房主如何调整敌人血量)。每个人在「选择存档」中选好栏位。全员点「准备」后，房主点「开始合作」开普通局，或按[联机自定模式](#联机自定模式)的步骤开自定局。

### 存档与成就

首次在房间内选中原版存档所在的栏位时，MOD 会自动导入一份副本。联机进度单独保存在 `save\SeamlessSave`，不回写原版 Steam 云存档。想独自继续积累联机进度，可以从 `PlayCoop.exe` 启动单人游戏。从 Steam 库正常启动则使用原版存档。

服装和头部按联机存档栏位保存。做客机时换好的造型，重开或下次自己建房时仍会保留。删除栏位后从默认造型开始，重新导入时采用导入存档里的造型。

Steam 成就默认开启，每人可在「多人游戏」中单独切换。工坊版首次启动新版本或手动完整替换安装包后，开关恢复默认。每日挑战排行榜保持关闭。

两种安装方式共用同一套联机存档。工坊版的启动日志位于 `%LOCALAPPDATA%\DeadCells\SeamlessCoop\Workshop\logs\launch.log`，手动安装版位于 `Dead Cells\SeamlessCoop\logs\launch.log`。退出游戏后取消订阅或移除手动安装目录即可卸载，保留 `save\SeamlessSave` 便能继续使用联机进度。

## 多人玩法

### 不同进度的玩家，谁来当房主？

想帮队友补符文，建议让**还没拿到符文的人开房**。想一起挑战后期路线，可以让**已开通路线的人开房**。地图、难度和涉及世界进度的剧情分支以房主为准。每个人沿用自己的联机存档，进房时不会把过去的解锁进度复制给队友。

每项能力单独判断。以蜘蛛符文为例，哪怕两人持有的 BOSS 细胞一样多，也可能只有一人会爬墙。

| 组队情况 | 这一局能做什么 | 回到自己的世界后 |
| --- | --- | --- |
| 低进度加入高进度，只有房主会爬墙 | 客机可以借用蜘蛛符文，和房主一起爬墙。 | 如果只借用过，客机回去后仍不会爬墙。 |
| 高进度加入低进度，只有客机会爬墙 | 客机照常爬墙。房主无法借用客机已有的符文。 | 客机保留原有能力。若这局帮房主拿到蜘蛛符文，房主也能保留。 |
| 进度相同 | 两人都有就都能爬墙。两人都没有，就一起去拿。 | 原有符文照常保留。两人都缺时，一人拿到，两人都能永久解锁。 |

**借用只在本局生效，也不会触发对应的 Steam 符文成就。** 即使借用了符文，只要本局还能真正取得它，依然可以永久解锁。如果房主的世界里已经没有对应的获取事件，就换缺符文的队友开房。

- **可以借用的六种符文**包括藤蔓符文、传送符文（「摩擦生电」）、牧羊符文（震碎地板）、蜘蛛符文（爬墙）、人造人符文（飞头）和探险家的符文（揭示地图）。
- **可以临时通行的地点**包括城堡边陲吊桥、牢房巨人门、墓地山洞门、沉船钥匙门、码头传送点和里希特入口。借道不会永久开门。本局共同解锁的这些通路会记入各自的联机存档。
- **随机装备按个人解锁池生成。** 高进度玩家加入低进度世界时，仍能随机到自己解锁过的装备。如果房主的牢房里没有自选武器组合，大家就在普通初始武器处选装备。

### 不死海滩怎么进？谁能永久开门？

**房主已经解锁入口，或者本局有人解开机关，全队就能通行。** 想把入口永久记入自己的联机存档，每位还没解锁的玩家都要穿着**邪教徒装束**，在存活时亲自到门口解谜。房主和客机都能解谜，队友先开了门也能补解。

| 你遇到的情况 | 这一局怎么进 | 谁能永久解锁 |
| --- | --- | --- |
| 你是已解锁的客机，房主还没解锁 | 你活着到门口就能投票，穿什么都可以。其他未解锁的存活队员仍要等本局有人解谜。 | 你保留原有解锁，其他人不会继承。 |
| 房主和客机都没解锁，都穿着邪教徒装束到达门口 | 两人可以先后解谜，然后各自投票。 | 两人都能永久解锁。 |
| 双方都没解锁，只有一人穿着邪教徒装束 | 穿装束的人解谜后，另一人也能在门口投票。谁当房主都一样。 | 只有亲自解谜的人。 |
| 房主已解锁，你还没解锁 | 普通装束可直接投票。穿着邪教徒装束到达门口，还能单独触发解谜。 | 你亲自解谜后才会永久解锁。 |
| 你在到达门口前倒地 | 存活队员一致投票后，你随队进入并复活。房主倒地时也一样。 | 即使穿着邪教徒装束，随队过门也不会新增解锁。 |

所有存活队员都要在入口确认。看到无法进入的提示时，这次交互不会计票，等队友解开机关后再按一次交互键即可。如果只剩一名已解锁的客机存活，他可以独自投票，带倒地的队友一起过门。

### BOSS 细胞怎么拿？

**持有几颗**看你自己的联机存档，**激活几颗**看房主本局选择的难度。零细胞玩家可以跟队挑战五细胞难度，进房时自己的存档里仍是零颗。

#### 第一至第四颗，按本局新获得的编号共享

在普通流程中，击败**国王之手、王后或德古拉最终形态**都有机会拿到前四颗。游戏会逐颗检查本局难度和个人持有情况。

| 本局激活的细胞数 | 满足难度要求的 BOSS 细胞 |
| --- | --- |
| 0 颗 | 第 1 颗 |
| 1 颗 | 第 1、2 颗 |
| 2 颗 | 第 1 至 3 颗 |
| 3、4 或 5 颗 | 第 1 至 4 颗 |

**本局有人新获得其中一颗，缺少同一编号的队友也会解锁。** 已有的编号不会重复计算。如果满足多颗的条件，一局就有机会补齐多颗。

下面以击败国王之手并拾取掉落为例，假设全队都满足原版奖励条件。

| 组队情况 | 本局难度 | 这场战斗能拿到什么 |
| --- | --- | --- |
| 客机 0 颗，房主 5 颗 | 5 细胞 | 客机最多可以补齐前四颗，房主仍是 5 颗。 |
| 客机 4 颗，房主 0 颗 | 0 细胞 | 房主可以取得第 1 颗，客机保留原来的 4 颗。 |
| 两人都持有前 2 颗 | 2 细胞 | 两人都可以拿到第 3 颗。 |
| 两人都持有前 2 颗 | 1 细胞 | 两人都已有前两颗，仍各持 2 颗。 |

#### 第五颗，击败巨人后按个人资格领取

全队看到的战败演出由房主的世界决定。击败巨人时，只有**自己已集齐前四颗、还缺第五颗，且本局为四或五细胞难度**的玩家可以领取。谁打出最后一击不影响资格。使用形态（Aspect）时，以及在训练、Boss Rush 和计分模式下，这项奖励按原版规则禁用。

| 击败巨人前自己持有 | 本局难度 | 击败巨人后自己持有 |
| --- | --- | --- |
| 0 颗 | 5 细胞 | 0 颗 |
| 前 3 颗 | 4 细胞 | 3 颗 |
| 前 4 颗 | 3 细胞 | 4 颗 |
| 前 4 颗 | 4 或 5 细胞 | 5 颗 |
| 已有 5 颗 | 4 或 5 细胞 | 5 颗 |

房主已拿过第五颗时，大家可能看到普通演出，符合条件的队友仍会在自己身旁收到第五颗。反过来，即使全队都看见巨人交出细胞，也只有符合条件的人能领取。第五颗只写入领取者的联机存档。

**如果先打巨人，再拿齐前四颗呢？** 比如你以零颗加入五细胞难度的队伍，击败巨人后才从国王之手处拿齐前四颗。这时不会补发第五颗。下次带着前四颗，在四或五细胞难度再击败巨人即可。

### 哪些进度全队共享，哪些各自结算？

| 内容 | 联机规则 |
| --- | --- |
| 剧情与结局 | 本局共同推进的主要剧情记入各自存档。比如，零细胞玩家跟队击败收藏家，也会记下这次剧情进度。收藏家本身不掉落 BOSS 细胞。 |
| 通关与奖励 | 通关次数、连胜各自累计。需要特定装束或其他个人条件的奖励，按每个人自己的状态结算。 |
| 装备图纸 | 一人捡到，全队携带。成功交付后，每个人都能在收藏家处投资。交付前团灭，图纸会丢失。 |
| 收藏家 | 每个人自己决定怎么花细胞。投资进度单独保存，谁投满，谁永久解锁。 |
| 传奇铸造所 | `+`、`++` 和 `S` 三档分别记录每个人实际投入的细胞数。中途退出或换房主后，选回同一联机存档就能接着投。可投资的上限仍由本局难度决定。 |
| 探索与战斗记录 | 关卡到访、路线发现、击杀统计和 Boss Rush 解锁按个人记录。 |

### 把合适的装备留给队友

宝箱、商店和怪物掉落的随机装备按玩家独立生成。**从身上换下或丢出的装备**，同一关的队友都能捡，每件只有一份。

比如，你开出一把适合队友的弓，可以先捡起，再换下来或从背包丢出。弓的等级和词条会保留。即使队友还没永久解锁这把弓，也能在本局使用。

**地上掉落的食物和血瓶补充道具**可以直接留给队友。每个人原本的掉落都保留。例如一只怪物原本给三个人各掉一份食物，地上就有三份，可以分着吃，也可以都留给同一个人。每份只能使用或回收一次，效果归操作的玩家。食物保留感染或诅咒等属性。

商店买的补给归买家。击败拟态魔后，买下的那份仍留给买家，额外掉落的那份可以分享。

**银行借款**按个人结算。每个人自己决定还钱还是砸开还款门。砸门的诅咒由本人承担，队友仍可使用各自的提款机。

### 队友倒地，救人还是留血瓶

- **就地救援**　靠近队友并按住交互键，花自己的一口血瓶把队友救起来。被救起的玩家获得 **3 秒无敌**，不会消耗「死而复生」。
- **带队过关**　如果出口就在眼前，所有存活队员可以在同一出口确认过关，倒地队友会在下一关以一半生命复活。

等待救援时可以观战。击败最终 BOSS 后，倒地队友也会起身参与结局。跳过结局和手动重开都需要全员同意，倒地的玩家也有一票。

### 剧情演出与结局

国王之手的入场、王后的入场对白和遗言、收藏家的特殊对话会认出每位玩家当时的身份。穿国王、白王装束或本局已附身国王的玩家，可以和穿普通装束的队友看到不同的演出。王后会分别记住你以国王和普通身份与她见过面。

德古拉会认出阿鲁卡多、里希特等特定装束。每个人单独记录看过的入场演出，能否跳过取决于自己是否看过对应版本。先看完入场的人可以走动，等队友看完或跳过再一起开战。

击败收藏家后，每个人按自己当时的身份观看结局，服装奖励按各自的原版条件解锁。先完成结算的人会等队友看完各自的结局，全队再使用同一枚新种子开始下一局。

### 房主如何调整敌人血量

想让小怪更容易清掉，同时保留 BOSS 战的难度？房主可以在开局前点 **「敌人血量」**，单独调低「小怪与精英」，保留「BOSS」的默认值。**普通合作和自定合作都生效**，敌人的攻击力保持不变。

两项都可以输入 **0 到 200 的整数**，表示每多一名玩家，额外增加多少百分比的单人血量。单人血量已经计入房主的辅助模式设置。设为 **0%** 时，人数不会额外增加这类敌人的血量。

例如三人组队，把「小怪与精英」设为 **50%**，「BOSS」保留 **150%**。队伍比单人多了两人，原本 100 血的小怪就有 200 血，原本 1,000 血的 BOSS 就有 4,000 血。

| 敌人类型 | 默认每多一人 | 2 人 | 3 人 | 4 人 | 5 人 | 6 人 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 小怪与精英 | +80% | 1.8 倍 | 2.6 倍 | 3.4 倍 | 4.2 倍 | 5 倍 |
| BOSS | +150% | 2.5 倍 | 4 倍 | 5.5 倍 | 7 倍 | 8.5 倍 |

表中是人数带来的倍率。设置界面会预览叠加辅助模式后的总血量百分比。点 **「保存并返回」**，所有队友都能在房间里看到两项加成。想用回表中的数值，点「恢复默认」后再保存。

**换房主后用谁的设置？** 每台电脑单独保存自己的房主设置，所有联机存档栏位共用。加入好友的房间时跟随好友的设置，下一次自己建房时仍会用回自己保存的数值。

### 辅助模式跟随谁

**客机加入房间后临时使用房主的世界设置。** 主动离房或房主断开后，客机自动恢复入房前的辅助模式设置，下次自己建房也会用回自己的设置。

| 选项 | 联机时如何生效 |
| --- | --- |
| 敌人生命值 | 房主在开局前设置。开始合作后全员锁定，房主也无法在战斗中调整。 |
| 敌人伤害、陷阱伤害、敌人减速、招架和陷阱辅助、地图揭示、拟态魔设置 | 跟随房主。房主调整后，退出辅助模式菜单时同步给队友。 |
| 自动攻击、自动破门 | 各自选择，互不影响。 |
| 死亡后继续 | 联机时沿用倒地、救援和团灭重开规则。 |

游戏先应用辅助模式的「敌人生命值」，再乘以房间设置的人数倍率。例如三人局中，房主设为 50%，使用默认加成，小怪和精英的血量约为原版单人的 130%，BOSS 约为 200%。即使房主重置或关闭辅助模式，当前敌人和后续生成的敌人仍沿用开局时的血量倍率。想换倍率，请退出房间重新设置。

### 敌人会追谁

敌人会根据距离和近期受到的伤害选择目标。BOSS 追击同一名玩家越久，越容易被其他队员吸引。队友可以趁机上前接手，让受伤的玩家退开喝血瓶。

### 联机自定模式

**每个人挑自己想随机到的装备，房主决定全队怎么玩。** 例如房主想练近战，队友想玩远程，两人可以分别排除弓和近战武器，一起挑战房主选定的三细胞难度。进入联机房间后，所有人都能使用自定功能，无需先取得自定符文。

#### 怎么开一局自定合作？

1. **所有人先选存档。** 每个联机存档栏位都有自己的装备排除列表。如果想沿用上次的选择，直接点「准备」即可。
2. **客机**点「自定装备池」，取消勾选不想随机获得的装备。返回房间时自动保存。已经准备的客机打开装备池会取消准备，改完后请再点一次「准备」。
3. **房主**也要点「准备」。全员准备后，房主点「自定合作」，在原版自定界面选好自己的装备和全队规则，从这个界面开始游戏。房主也可以提前设置，返回房间时会保存。若有人尚未准备，房主尝试开局时会收到提示，等全员准备好后再进「自定合作」开局即可。

#### 哪些设置各自生效，哪些跟随房主？

| 设置 | 生效方式 |
| --- | --- |
| 近战武器、远程武器、盾牌、放置物、手雷和其他技能 | 房主和每名客机分别筛选。每个人在自己已解锁的装备里排除不想要的物品。没设置过的栏位沿用自己的完整解锁池。 |
| 难度与资源 | 房主选择本局激活的 BOSS 细胞数、初始金币、血瓶上限和锻造所等级等。低进度客机能跟队挑战更高难度，自己持有的 BOSS 细胞数仍按个人进度计算。 |
| 战斗与掉落规则 | 变异的可选范围和数量、诅咒宝箱增加的层数、无限弹药、无色装备和词条开关等由房主统一设置。 |
| 固定种子 | 房主可以关闭固定种子，或填写 `1` 至 `999999`。固定种子只用于本次开局。全员投票重开或通关后开始下一局时，全队换用同一枚新种子，沿用其他规则和个人排除列表。 |

**排除一件装备后，还能从队友手里拿到吗？** 可以。比如你排除了某把弓，队友仍可能从宝箱、商店或怪物掉落里获得它。队友把弓捡起来再换下或丢出，你就能捡来用。即使你还没解锁它，也能在本局使用。图纸交付后全队都能投资，谁投满细胞，谁永久解锁。只有图纸、尚未解锁的装备不会加入你的随机池。

**换房主、换档或改玩普通局会怎样？** 个人列表保存在本机的 `save\SeamlessSave`，跟随联机存档栏位。换房间或改当房主都能沿用，换栏位就读另一个栏位的设置。新房主决定下一局的世界规则，客机原先当房主时保存的规则仍留在自己电脑上。联机自定设置与单人自定预设分开保存。

想开普通局时，全员准备后由房主点「开始合作」。普通局仍沿用房间里的「敌人血量」，暂时停用自定模式里的世界规则和个人装备排除列表。下次选「自定合作」时，可以继续使用之前保存的自定设置。

## 掉线重连与续玩

**房主还在局内，客机点「重新连接上局」。房主也退出了，就由原房主重新建房，点「继续上局」。**

普通合作和自定合作都支持。每人使用原来的 Steam 账号和自己上次用的联机存档栏位，保持与房主的 Steam 好友关系。队员之间的栏位编号可以不同。请使用开局时的游戏和 MOD 版本。BOSS Rush 和旧版未生成保存点的对局无法续玩。

| 情况 | 怎么做 |
| --- | --- |
| 房主还在玩，客机掉线或游戏关闭 | 短暂掉线后，客机回到主菜单会自动尝试重连一次。重新打开游戏或主动离开后，可以在主菜单确认「存档」栏位，再点「多人游戏」→「重新连接上局」。过场或切图时稍等片刻。 |
| 全队打算下次再玩 | 请房主按 `Esc` 选择「退出游戏」并确认，等保存完成。如果出现保存失败提示，选「返回」，等队友结束对话、选卷轴等操作后重试。选「直接退出」会沿用上次成功的保存。 |
| 另一天继续同一局 | 原房主重新建房，邀请至少一名原队友。各自选回原栏位，全员准备后，由房主核对「继续上局」旁的时间再点击。未到的原队友以后可以通过「重新连接上局」加入。 |

**找不到按钮，或者「继续上局」是灰色的？** 客机先在主菜单的「存档」里选回原栏位。房主在房间里选回开这局时使用的栏位。请确认在场的都是原队员，各自有同一局的保存记录，并且都已准备。

### 回来时队伍已经走远了怎么办？

开局后只允许原队员返回，房主不能交接。客机暂离时，其他人可以继续前进。重连时会跟上房主所在的关卡。

- 存活状态下重连，画面恢复后你有 **3 秒无敌**，可以先躲开附近的攻击。
- 倒地后掉线，回到同一关通常仍需救援。队友在你离线期间带队过关，或击败国王之手后仍在王座之间，你会随队复活。获胜后才倒地的玩家仍需救援。
- 如果唯一存活的客机掉线，留在游戏里的人都已倒地，这一局就按团灭结算。重建房间续玩时，至少要有一名到场队员能以存活状态进入游戏。

**灯塔追逐战**中，重连会跟上队伍当前的楼层、火焰高度和三侍女的战斗阶段。如果原来的落脚点已经被火焰淹没，游戏会优先把你带到队友附近的安全位置。队友倒地后，存活玩家仍可继续战斗，等所有存活玩家离开已打完的平台，追逐就会继续。

**里希特挑战**中，随队进入挑战的客机掉线后，可以重连并继续使用自己的里希特。没随队进入的队员请等队伍回到城堡再重连。如果全队在挑战中退出，下次续玩从城堡内的挑战入口开始，保留进入挑战前的原角色进度。

### 什么时候保存？哪些进度会保留？

每关加载完成、队伍进入关卡后，游戏会在各自电脑上保存。房主正常退出时，全队还会再保存一次。房主意外退出后，重新组队会回到全队上次确认的保存点。客机进程突然中断时，最后几步操作可能还没写入本机。重连和续玩时，本局计时会与房主对齐。

续玩沿用这一局的怪物和 BOSS 血量加成、辅助模式敌人生命值和自定模式规则。辅助模式中可在局内修改的选项按房主当前设置生效。已保存的个人解锁和投资进度会保留。本局投资的细胞只扣一次，其他单人对局中的投资不会扣减本局余额。

**每个联机栏位只保留一局。** 「开始合作」和「自定合作」会开新局，首次保存成功后替换原记录。全员确认重开、团灭或通关会结束旧局。删除栏位或重新导入会清除该栏位的续玩记录。

备份时，请每位玩家退出游戏后复制自己电脑上的整个 `save\SeamlessSave` 文件夹，包括所有以 `user_N.resume` 开头的文件。

## 从源码构建

在 Windows 上用 PowerShell 7 进入项目根目录运行以下命令。

```powershell
& ./build/Bootstrap.ps1
& ./build/Pack.ps1
& ./.work/dotnet/dotnet.exe test tests -c Release
```

[构建准备脚本](build/Bootstrap.ps1) 下载并校验 .NET SDK 11.0.101 和 DCCM v35.16.4。[打包脚本](build/Pack.ps1) 在 `dist` 目录生成完整包和 SHA-256 校验文件。

## 来源与许可

感谢贡献者 [ArtemNA](https://github.com/ArtemNA) 在 [PR #1](https://github.com/WeiWanDeMeng/DeadCells-SeamlessCoop/pull/1) 中为联机界面和启动器加入英语、俄语支持，并修复了使用西里尔字母的 Windows 系统上创建桌面快捷方式失败的问题。

这是玩家制作的非官方 MOD，需要另行安装 Steam 版《死亡细胞》。游戏与商标归各自权利人所有。

- 本项目新增代码采用 [MIT 许可证](LICENSE)。
- [同步模块](src/Sync)、部分测试和翻译资源改编自 [DeadCellsMultiplayerMod](https://github.com/vaiserYT/DeadCellsMultiplayerMod/tree/10d895ba389368f57e496b0b6ec7a9c06dd91984)，保留[上游 MIT 许可和版权声明](licenses/Sync-MIT.txt)。
- MOD 使用 [Dead Cells Core Modding](https://github.com/dead-cells-core-modding/core/releases/tag/v35.16.4) 加载。其他组件见[第三方来源和许可](licenses/Sources.txt)。

---

# Dead Cells · Seamless Co-op

[简体中文](#死亡细胞--无缝联机) · **English**　｜　[Getting started](#getting-started) · [Playing together](#playing-together) · [Reconnect or resume](#reconnecting-and-continuing-a-run) · [Building from source](#building-from-source) · [Credits and licenses](#credits-and-licenses)

Team up with Steam friends in a party of **2–6 players**. Bring your own saves and set out together from the Prisoners' Quarters. Split up to hunt for blueprints, keep an eye out for gear your friends could use, then meet at the exit. Friends can reconnect if they drop out, and you can pick up an unfinished run another day.

**This mod supports only the Steam version of Dead Cells on Windows x64.** The supported game build is `23762174`.

**[Subscribe on Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3861553814)** · **[Download the full 2.1.5 package](https://github.com/WeiWanDeMeng/DeadCells-SeamlessCoop/releases/download/v2.1.5/SeamlessCoop-2.1.5-win-x64.zip)** · [SHA-256 checksum](https://github.com/WeiWanDeMeng/DeadCells-SeamlessCoop/releases/download/v2.1.5/SeamlessCoop-2.1.5-win-x64.zip.sha256) · [Quick start guide in Chinese](QuickStart.txt)

## Getting started

**Workshop and GitHub players can play together.** Everyone needs the same game and mod versions. We recommend enabling the same DLC. Each player can choose either installation method. Both include DCCM 35.16.4. There's no need to subscribe to a separate framework or replace any game files.

| Installation | First launch | Updates |
| --- | --- | --- |
| [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3861553814) | Subscribe and wait for Steam to finish downloading. In your Steam Library, right-click Dead Cells and choose **Manage → Browse local files**. Go up two folders to `steamapps`, then run `workshop\content\588650\3861553814\PlayCoop.exe`. | Steam handles updates. Wait for the download to finish before launching. |
| GitHub full package | Close the game. Extract the entire `SeamlessCoop` folder into the game directory, then run `Dead Cells\SeamlessCoop\PlayCoop.exe`. | Close the game and replace the entire old `SeamlessCoop` folder. Keep `save\SeamlessSave`. |

Both installations offer a desktop shortcut on first launch. **The co-op interface follows the game language. The launcher follows the Windows display language.** Both support Chinese, English and Russian, with English as the fallback for other languages.

1. Sign in to your own Steam account, add the host as a friend and enable the Steam Overlay.
2. Run `PlayCoop.exe` from your chosen installation. Press Space at the first DCCM prompt. Launching directly from your Steam Library still starts the original game.
3. The host opens **Play multiplayer**, selects **Create a friends lobby** and invites Steam friends. Accept the invitation from the modded main menu. To join by code instead, have the host select **Copy lobby code** and send it to you. Copy the code, then select **Play multiplayer → Join a friend → Join with a copied lobby code**.
4. **For a new run**, the host can check [Assist Mode](#whose-assist-mode-settings-apply) and the lobby's [enemy health bonuses](#adjusting-enemy-health). Once everyone has chosen a slot under **Select save** and clicked **Ready**, the host can select **Start co-op** for a normal run or follow the [co-op Custom Mode instructions](#co-op-custom-mode).

### Saves and achievements

The first time you select a slot in the lobby, the mod imports a copy of the original save in that slot. It stores co-op progress separately in `save\SeamlessSave` and leaves your original Steam Cloud saves untouched. To keep making progress on a co-op save by yourself, launch through `PlayCoop.exe` and play solo. Launching from your Steam Library uses your original saves.

Each co-op slot remembers your outfit and head. Changes you make as a guest carry over when you restart or host your own game later. Deleting a slot resets your appearance to the defaults. Importing a save uses the outfit and head from that save.

Steam achievements are on by default. Each player can toggle them independently under **Play multiplayer**. The setting returns to **On** when you first launch a new Workshop version or replace the full package manually. Daily Challenge leaderboards stay disabled.

Both installation methods use the same co-op saves. The Workshop launch log is at `%LOCALAPPDATA%\DeadCells\SeamlessCoop\Workshop\logs\launch.log`. For a manual installation, check `Dead Cells\SeamlessCoop\logs\launch.log`. To uninstall, close the game, then unsubscribe or remove the manual installation folder. Keep `save\SeamlessSave` to use your co-op progress again.

## Playing together

### Who should host if your progress differs?

To help a friend earn a rune, **let the player who needs it host**. To explore a later route, **let someone who has opened it host**. The host's world determines the map, difficulty and story branches that depend on world progress. Everyone keeps their own co-op save. Joining a lobby doesn't copy past unlocks to teammates.

The game checks each ability separately. Two players can have the same number of Boss Stem Cells and still differ in whether they can climb walls with the Spider Rune.

| Party | During the run | Back in your own world |
| --- | --- | --- |
| A guest joins a more advanced host. Only the host can climb. | The guest can borrow the Spider Rune and climb alongside the host. | If the guest only borrowed the rune, they lose the ability to climb when they leave. |
| A guest joins a less advanced host. Only the guest can climb. | The guest can still climb. The host can't borrow the guest's rune. | The guest keeps the ability. If the party helps the host earn the Spider Rune during this run, the host keeps it too. |
| Both players have the same progress. | If both have the rune, both can climb. If neither has it, you can go find it together. | You keep any rune you already had. If both of you needed it, one pickup unlocks it permanently for both. |

**Borrowing a rune lasts for the current run and doesn't trigger its Steam achievement.** You can still unlock a borrowed rune permanently if you earn it during the run. If the event that awards it is gone from the host's world, have the player who needs the rune host the next run.

- **Six runes can be borrowed.** These are the Vine Rune, Teleportation Rune (rub the teleportation stones), Ram Rune (break floors), Spider Rune (climb walls), Homunculus Rune (detach your head) and Explorer's Rune (reveal the map).
- **Temporary access** covers the Castle's Outskirts drawbridge, the Giant's door in the Prisoners' Quarters, the Cavern entrance in the Graveyard, the door that takes the Shipwreck Key, the dock teleporters and the entrance to Richter Mode. Using a route the host already opened gives you temporary access. If you unlock a route together during the run, everyone keeps it.
- **Random gear comes from your own pool of unlocked items.** A guest who has progressed further can still find their own unlocks in a less advanced host's world. If the host doesn't have starting weapon sets in the Prisoners' Quarters, everyone can choose from the regular starting weapons.

### How do you enter the Undying Shores and unlock the door permanently?

**Everyone can enter if the host has already unlocked the door or someone solves the puzzle during this run.** To unlock the entrance permanently on your own co-op save, wear the **Cultist Outfit**, reach the door alive and solve the puzzle yourself. Hosts and guests can each solve it, even if a teammate has already opened the door.

| Situation | How to enter this run | Who keeps the unlock? |
| --- | --- | --- |
| You're a guest who has unlocked the door, but the host hasn't. | Reach the door alive and vote in any outfit. Living teammates who haven't unlocked it still need someone to solve the puzzle this run. | You keep your unlock. Others don't inherit it. |
| Neither of you has unlocked the door. Both arrive in the Cultist Outfit. | Take turns solving the puzzle, then each cast a vote. | Both of you. |
| Neither of you has unlocked it. Only one wears the Cultist Outfit. | Once the player in the outfit solves the puzzle, the other can also vote at the door. Either player can host. | Only the player who solved the puzzle. |
| The host has unlocked it, but you haven't. | You can vote immediately in a regular outfit. Arrive in the Cultist Outfit to trigger your own puzzle. | You gain the permanent unlock only if you solve it yourself. |
| You go down before reaching the door. | When all survivors vote to enter, you go through with them and revive. The same applies to a downed host. | Being carried through grants no new unlock, even in the Cultist Outfit. |

Every living player must confirm at the entrance. If you see a message saying you can't enter, that interaction doesn't count as a vote. Interact again after a teammate solves the puzzle. If the only survivor is a guest who has unlocked the door, their vote alone can bring all downed teammates through.

### How do you earn Boss Stem Cells?

**How many you own** depends on your co-op save. **How many are active** depends on the difficulty the host chose for this run. For example, if you join a five-cell (5 BC) run with zero Boss Stem Cells, you still own zero when you enter the lobby.

#### The first four cells are shared by number as you earn them

In a regular run, you can earn the first four cells by defeating **the Hand of the King, the Queen or Dracula's final form**. The game checks each cell against the current difficulty and the cells you already own.

| Active cells | Cells that meet the difficulty requirement |
| --- | --- |
| 0 | 1st |
| 1 | 1st and 2nd |
| 2 | 1st through 3rd |
| 3, 4 or 5 | 1st through 4th |

**When someone earns a new cell during the run, teammates missing that same numbered cell unlock it too.** Cells you already have don't count twice. If you meet the requirements for several cells, you can catch up by more than one in a single run.

Here are examples for a party that defeats the Hand of the King and picks up the drop. Assume everyone meets the base game's reward conditions.

| Party | Difficulty | What can you earn? |
| --- | --- | --- |
| Guest owns 0, host owns 5 | 5 BC | The guest can earn up to the first four cells. The host keeps all five. |
| Guest owns 4, host owns 0 | 0 BC | The host can earn the first cell. The guest keeps all four. |
| Both own the first 2 | 2 BC | Both can earn the third cell. |
| Both own the first 2 | 1 BC | Both already own the two eligible cells, so each stays at two. |

#### The fifth cell depends on individual eligibility when the Giant falls

The host's world determines which defeat scene the party sees. To receive the fifth cell, **you must already own the first four, still need the fifth and defeat the Giant at 4 or 5 BC**. Anyone can land the final blow. The base game's restrictions still apply. This reward is disabled with an Aspect equipped and in training, Boss Rush and scoring modes.

| Cells you own before the fight | Difficulty | Cells you own after defeating the Giant |
| --- | --- | --- |
| 0 | 5 BC | 0 |
| First 3 | 4 BC | 3 |
| First 4 | 3 BC | 4 |
| First 4 | 4 or 5 BC | 5 |
| All 5 | 4 or 5 BC | 5 |

If the host already has the fifth cell, the party may see the usual defeat scene. Eligible teammates still get a fifth cell next to their own character. Even if everyone sees the Giant hand over a cell, only eligible players can collect it. The fifth cell is saved only for the player who receives it.

**What if you beat the Giant before collecting the first four?** Suppose you join a 5 BC run with zero cells, defeat the Giant and later earn the first four from the Hand of the King. You won't receive the fifth retroactively. Bring those four cells into a future run and defeat the Giant again at 4 or 5 BC.

### Which progress is shared and which is personal?

| Progress | How it works in co-op |
| --- | --- |
| Story and endings | Major story events you complete together are recorded in each player's save. For example, a player with zero cells who helps defeat the Collector gets that story progress too. The Collector doesn't drop a Boss Stem Cell. |
| Clears and rewards | Clears and win streaks are tracked separately. Rewards that require a particular outfit or another personal condition depend on each player's own state. |
| Gear blueprints | When one player picks up a blueprint, the whole party carries it. Once delivered, everyone can invest cells at the Collector. If the party wipes before delivery, everyone loses the blueprint. |
| The Collector | You decide how to spend your cells. Each player's investment is saved separately. You permanently unlock an item when you finish paying for it. |
| Legendary Forge | The `+`, `++` and `S` tiers each track the cells you put in. Even if you leave mid-run or switch hosts, choose the same co-op save to keep investing where you left off. The current difficulty still sets the investment cap. |
| Exploration and combat records | Biomes visited, routes discovered, kill counts and Boss Rush unlocks are tracked per player. |

### Passing gear and supplies to friends

Chests, shops and enemy drops roll random gear separately for each player. Once you **swap out or drop a piece of gear**, teammates in the same biome can pick it up. There's only one copy of each item you drop.

If you find a bow that suits a friend's build, pick it up first, then swap it out or drop it from your backpack. The bow keeps its level and affixes. Your friend can use it for this run even if they haven't permanently unlocked it.

**Dropped food and flask refills** can go straight to a teammate. Everyone's original drops are preserved. If an enemy would drop one piece of food for each of three players, all three pieces appear on the ground. Split them up or leave all three for one friend. Each piece can be used or recycled once. The player who uses or recycles it gets the effect. Food retains properties such as infection or curses.

Supplies bought in a shop belong to the buyer. After you defeat a Mimic, the item you paid for is still yours. You can share the extra drop.

**Bank loans** are personal. Each player decides whether to repay their own debt or break the repayment door. Only the player who breaks the door takes the curse. Teammates can still use their own ATMs.

### Revive now or save a flask charge?

- **Revive on the spot.** Stand near your teammate and hold the interact button to spend one charge from your own flask and revive them. The revived player gets **3 seconds of invulnerability** without consuming Ygdar Orus Li Ox.
- **Take the exit together.** If the exit is close, all surviving players can confirm at the same exit. Downed teammates return with half health in the next biome.

You can spectate while waiting for help. Defeating the final boss also brings downed teammates back for the ending. Skipping the ending or manually restarting a run requires everyone's approval. Downed players get a vote too.

### Cutscenes and endings

The Hand of the King's entrance, the Queen's opening dialogue and last words, and the Collector's special dialogue reflect each player's identity at the time. Players wearing the King or White King outfit, or those who have possessed the King during this run, may see different scenes from teammates in regular outfits. The Queen keeps separate records of whether she has met you as the King and in your usual form.

Dracula recognizes specific outfits, including Alucard and Richter. Your save tracks which versions of his entrance you've seen. You can skip a version once you've watched it yourself. If you finish first, you can move around while the others watch or skip their scenes. The fight starts when everyone is ready.

After defeating the Collector, you see the ending for your own identity. Outfit rewards follow the base game's conditions for each player. If you finish first, you wait for the rest of the party to see their endings. Everyone then starts the next run together with the same new seed.

### Adjusting enemy health

Want to clear regular enemies faster while keeping boss fights challenging? Before the run, the host can open **Enemy health**, lower **Mobs and elites** and leave **BOSS** at its default. **These settings apply to both normal and custom co-op runs.** Enemy attack power stays the same.

Each field takes a **whole number from 0 to 200**. Each extra player adds this percentage of the enemy's single-player health, including the host's Assist Mode setting. At **0%**, party size adds no extra health for that category.

For example, in a three-player party, set regular enemies and elites to **50%** and leave bosses at **150%**. There are two extra players. An enemy with 100 base HP will have 200 HP, and a boss with 1,000 base HP will have 4,000 HP.

| Enemy type | Default per extra player | 2 players | 3 players | 4 players | 5 players | 6 players |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Regular enemies and elites | +80% | 1.8× | 2.6× | 3.4× | 4.2× | 5× |
| Bosses | +150% | 2.5× | 4× | 5.5× | 7× | 8.5× |

The table shows the party size multipliers. The settings screen previews the total health percentage with Assist Mode applied. Select **Save and go back** so everyone can see both bonuses in the lobby. To go back to the values in the table, select **Reset to default** and save.

**What happens when you change hosts?** Each computer saves its own hosting preferences across all co-op save slots. You use your friend's values when joining their lobby. The next time you host, your own saved values return.

### Whose Assist Mode settings apply?

**Guests temporarily use the host's world settings.** When guests leave or the host disconnects, their original Assist Mode settings return automatically. They keep their own settings the next time they host.

| Option | How it works in co-op |
| --- | --- |
| Enemy health | The host sets it before starting. Once co-op begins, it locks for everyone, including the host during combat. |
| Enemy damage, trap damage, slower enemies, parry and trap assists, map reveal and mimic settings | Everyone follows the host. Changes sync when the host closes the Assist Mode menu. |
| Auto-attack and automatic door breaking | Each player chooses independently. |
| Continue after death | Co-op rules for knockdowns, revives and party wipes still apply. |

The game applies Assist Mode's enemy health setting first, then the party size multiplier. For example, in a party of three with 50% health and the default bonuses, regular enemies and elites have about 130% of their original solo health and bosses have about 200%. Even if the host resets or disables Assist Mode, existing enemies and future spawns keep the starting multiplier. To change it, leave the lobby and adjust the setting before hosting again.

### Who do enemies target?

Enemies choose targets based on distance and recent damage dealt to them. The longer a boss chases one player, the easier it becomes for another to draw its attention. Step in to give a wounded friend time to retreat and drink from their flask.

### Co-op Custom Mode

**Each player chooses what gear can drop for them. The host sets the rules for the party.** For example, a host practicing melee can exclude bows while a friend playing a ranged build excludes melee weapons. Both can play at the host's chosen 3 BC difficulty. Everyone in the lobby can use Custom Mode without first earning the Customization Rune.

#### How to start a custom run

1. **Everyone selects a save slot first.** Each co-op slot has its own gear exclusion list. To reuse your previous choices, just select **Ready**.
2. **Guests** open **Custom gear pool** and uncheck any items they don't want to roll. Changes save automatically when you return to the lobby. Opening the gear pool clears your ready status, so select **Ready** again after making changes.
3. **The host** must also select **Ready**. Once everyone is ready, the host selects **Custom co-op**, chooses their own gear and the party's rules in the game's Custom Mode menu, then starts the run from that screen. The host can also configure these settings early. Returning to the lobby saves them. Trying to start before everyone is ready brings up a prompt. Once the party is ready, reopen **Custom co-op** to start.

#### Which settings are personal and which follow the host?

| Setting | How it works |
| --- | --- |
| Melee weapons, ranged weapons, shields, deployables, grenades and other skills | The host and each guest filter their own gear. You can exclude items you've unlocked. A slot you haven't customized uses your entire unlocked pool. |
| Difficulty and resources | The host sets the active Boss Stem Cell count, starting gold, flask capacity, Forge level and related options. Guests can join a higher difficulty while keeping their own number of earned Boss Stem Cells. |
| Combat and drops | The host sets available mutations, how many you can choose, curse stacks from Cursed Chests, unlimited ammo, colorless gear and affix options for everyone. |
| Fixed seed | The host can turn this off or enter a value from `1` to `999999`. A fixed seed applies only to the initial run. After a unanimous restart vote or a clear, everyone starts together on a new seed. Other rules and personal exclusion lists carry over. |

**Can you still pick up gear you've excluded if a teammate gives it to you?** Yes. Even if you exclude a particular bow, a teammate may still find it in a chest, in a shop or as an enemy drop. Once they pick it up and swap it out or drop it, you can use it for the run, even if you haven't unlocked it. Delivering its blueprint lets everyone invest. You unlock the bow permanently when you finish paying for it yourself. A blueprint alone doesn't put an item in your random gear pool.

**What if you change hosts, switch slots or play a normal run?** Your personal list is stored locally in `save\SeamlessSave` for each co-op slot. Keep the same slot to reuse the list in another lobby or when you become the host. Changing slots loads that slot's choices. The new host chooses the world rules for the next run. Any rules you previously saved as a host stay on your computer. Co-op settings are saved separately from solo Custom Mode presets.

For a normal run, everyone readies up and the host selects **Start co-op**. Normal runs keep the lobby's enemy health settings and temporarily disable Custom Mode world rules and personal gear exclusions. Select **Custom co-op** again to reuse your saved settings.

## Reconnecting and continuing a run

**If the host is still playing, guests choose Reconnect to last run. If the host has left, the original host creates a lobby and chooses Continue last run.**

Both normal and Custom Mode co-op support this. Use your original Steam account and co-op slot and stay Steam friends with the host. Players can use different slot numbers. Use the same game and mod versions you started with. Boss Rush and older runs without a checkpoint can't be resumed.

| Situation | What to do |
| --- | --- |
| The host is still playing and a guest disconnects or closes the game | After a brief connection loss, the guest will try to reconnect once on returning to the main menu. If you relaunch the game or left on purpose, check your save slot on the main menu, then choose **Play multiplayer → Reconnect to last run**. Allow time for cutscenes and level transitions. |
| Everyone wants to stop for now | The host should press `Esc`, choose **Quit**, confirm and wait for the save to finish. If saving fails, choose **Back** and retry after everyone finishes any dialogue or scroll selection. **Quit anyway** keeps the last successful save. |
| You want to resume another day | The original host creates a lobby and invites at least one original teammate. Everyone selects their previous slot and readies up. The host checks the time on **Continue last run** and selects it. Other original teammates can join later using **Reconnect to last run**. |

**Missing a button, or is Continue last run greyed out?** Guests should check their slot under Saves on the main menu. The host should select their original slot in the lobby. Make sure everyone present played in the original party, has a save from that run and is ready.

### What if the party has moved on?

Only original players can return after the run starts. The host stays the same. The team can keep playing while a guest is away. Returning guests catch up to the host's current biome.

- If you rejoin alive, you get **3 seconds of invulnerability** once the screen fades in so you can dodge nearby attacks.
- If you disconnect while downed and return to the same biome, you usually still need a rescue. You revive if the team moved on to the next biome while you were away, or if they defeated the Hand of the King in your absence and are still in the Throne Room. If you went down after the victory, you still need a rescue.
- If the last surviving guest disconnects while everyone else is down, the run ends in a party wipe. To continue from a new lobby, at least one player present must be able to enter the game alive.

In the **Lighthouse**, you rejoin on the party's current floor with the flames and the Servants at the same stage as the host. If fire has overtaken your old position, the game looks for a safe spot near a teammate. Survivors can keep fighting if a teammate goes down. The chase resumes once all survivors leave the cleared platform.

During **Richter Mode**, guests who entered the challenge with the team can reconnect and continue as their own Richter. Anyone who missed the entrance should wait until the team returns to the castle. If everyone quits during the challenge, the team resumes at the challenge entrance in the castle with their original characters and pre-challenge progress.

### When does the game save, and what carries over?

Each computer saves its part of the run once the team has loaded into a biome and again when the host quits normally. If the host's game closes unexpectedly, the team resumes from the last checkpoint everyone confirmed. If a guest's game closes abruptly, their latest actions may still be pending on disk. The run timer syncs to the host when you reconnect or resume.

Resuming keeps the run's enemy and boss health bonuses, Assist Mode enemy health and Custom Mode rules. Assist Mode options that can change during a run follow the host's current settings. Each player keeps their saved unlocks and investments. Cells invested in this run are deducted only once. Spending cells in a separate solo run leaves your co-op balance untouched.

**Each co-op slot holds one run.** Start co-op and Custom co-op start a new run and replace the previous checkpoint on the first successful save. A unanimous restart, party wipe or completed run ends the old attempt. Deleting or reimporting a slot clears its checkpoint.

To back up a run, each player should close the game and copy their entire `save\SeamlessSave` folder, including all files starting with `user_N.resume`.

## Building from source

On Windows, open PowerShell 7 in the project root and run the following commands.

```powershell
& ./build/Bootstrap.ps1
& ./build/Pack.ps1
& ./.work/dotnet/dotnet.exe test tests -c Release
```

The [bootstrap script](build/Bootstrap.ps1) downloads and verifies .NET SDK 11.0.101 and DCCM v35.16.4. The [packaging script](build/Pack.ps1) writes the full package and its SHA-256 checksum file to `dist`.

## Credits and licenses

Thank you to [ArtemNA](https://github.com/ArtemNA) for contributing English and Russian support for the co-op interface and launcher, and for fixing desktop shortcut creation on Windows systems that use Cyrillic ([PR #1](https://github.com/WeiWanDeMeng/DeadCells-SeamlessCoop/pull/1)).

This unofficial, community-made mod requires a separate installation of Dead Cells on Steam. The game and trademarks belong to their respective owners.

- The project's original code is available under the [MIT License](LICENSE).
- The [synchronization module](src/Sync), some tests and translation resources are adapted from [DeadCellsMultiplayerMod](https://github.com/vaiserYT/DeadCellsMultiplayerMod/tree/10d895ba389368f57e496b0b6ec7a9c06dd91984). The [upstream MIT license and copyright notice](licenses/Sync-MIT.txt) are preserved.
- The mod loads through [Dead Cells Core Modding](https://github.com/dead-cells-core-modding/core/releases/tag/v35.16.4). See [third-party sources and licenses](licenses/Sources.txt) for the other components.
