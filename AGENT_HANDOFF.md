# Codex Handoff: AIC 潜行审阅、声视叠加与 1.15 新能力复核

## 2026-11-16 停止点与恢复入口（优先阅读）

### 当前环境、约束与用户意图

- 工作目录与Git根：`D:\steam\steamapps\common\Barotrauma\LocalMods\Abyss In Conflict`；分支`compat/unstable-1.15.24`。交接时`git status --short`共129行，包含大量既有修改/新增/删除；全部保留，未提交、未reset。
- 本轮最新要求是“更新AGENT_HANDOFF.md，保存本轮进度、未完成需求和下一步，然后停止”。因此本次仅更新交接，不开启新线程、不自动继续功能工作。恢复工作需用户后续明确指示。
- 用户禁止Python脚本直接写文件。源代码、测试和文档使用apply_patch；Python仅用于只读反编译和内存编译，运行旧temp脚本必须过滤`config.write_text`及末尾`.write_text`输出。
- 当前目录及此前查找的父目录未找到适用AGENTS.md；恢复时仍应重新核对规则与实际源码。不启动子代理，除非用户或适用规则明确授权。
- 本地游戏此前核实为1.15.30.0、LuaCs 1.0.103；分支名不代表实际DLL版本，恢复时以本地文件为准。

### 本轮已完成

- GDF四类NPC装甲预装氧气瓶；方阵兵同一NPC以两个等权ItemSet随机整套装备：PDW+8弹匣，或锻锤+32霰弹（枪内12、备用20）。两套保留盾内雷素电池和医疗品。仅新生成NPC生效。
- 队列审阅：用户反馈基本正常。EscortOrders改为单次遍历，保留同优先级首条语义；零散布射击安全检查改查一条射线，非零仍三条。
- 生物近战第一次实现及用户实测后的第二次修正均已写入，详见下方第十四、十五轮。当前代码使用躯干主肢体→攻击肢体→目标的两段路径，将穿过已举盾面的近战重定向到盾牌；原生攻击冷却和ItemDamage沿用，Husk部分攻击物品伤害为0，不擅自转换人物伤害。收起/损坏的盾不挡。
- 新增Pusher物理驱动，替换反射盾DoHoldItem作用域内原生逐帧SetTransformIgnoreContacts：动态速度追踪、连续碰撞、接触敌人时限制持盾者继续正向前进。保留友军通行，不改怪物坐标或BodyType。

### 关键文件

- `CSharp/Shared/Weapons/ReflectionShield.Melee.cs`：两段近战遮挡、UpdateAttack/ExecuteAttack挂钩、接触型Pusher识别与临时检测模式恢复。
- `CSharp/Shared/Weapons/ReflectionShield.Pusher.cs`：DoHoldItem作用域、MoveToTargetPosition拦截、物理追踪与前进限制。PushContext为struct，finalizer还原作用域；速度上限8sim/s、转速12rad/s；异常步长不除零。
- `CSharp/Shared/Weapons/ReflectionShield.cs`：插件注册新增挂钩。`ReflectionShield.Grip.cs`保留已调好的持盾/快捷栏逻辑。
- `CSharp/Shared/AI/ShieldFormation.cs`：Friendly改internal供Pusher复用，其余队列行为本轮未重写；相关Player/Shooting文件含上述低风险优化。
- `Items/reflection_shield.xml`：明确damagedbymonsters=true，描述同步。
- `Factions/npcsets.xml`：GDF氧气和方阵兵随机成套装备。
- `Docs/方阵反射盾与盾阵AI.md`：优化建议、近战拦截、物理方案与验证边界。

### 验证与已知限制

- 最终CLIENT及SERVER全部源码内存编译成功、0错误；实际Harmony挂钩安装及既有方阵/掩体/时元等回归通过。
- 新增几何检查含正面、绕后、越过盾顶、旋转平移、攻击起点在盾内；新增真实Farseer动态盾体对静态障碍，在30/60/120Hz持续前推两秒仍留在原侧，暂停步长和速度限幅通过。
- 测试中首次调用Factories不适配本地Farseer分支，已改为World.CreateRectangle并重跑通过；这是临时测试编译问题，不是当前生产代码错误。
- `git diff --check`已检查相关已跟踪源码/XML，无空白错误；存在Git LF→CRLF提示。新增文件为未跟踪状态，不要误认为不存在或丢弃。
- **没有完整Husk扑咬、其他近战生物、持盾动画、双向顶推及多人实机验收。用户上次报告仍穿透，后续第二次修正后尚未收到实测反馈；不能宣称彻底解决。**静态障碍物理回归不等于完整怪物布娃娃验收。
- 当前只适配本mod方阵反射盾，未泛化第三方盾；未决定增加零ItemDamage攻击的盾损，不自行添加。

### 未完成需求与下一步（恢复后按顺序）

1. 先读本入口与第十五轮，核对当前源码、Git及用户新反馈；不重复GDF装备、随机ItemSet和已通过的基础编译工作。
2. 优先实机验证最新盾修正：Husk站立扑咬、攻击肢体伸入、玩家持盾前顶、怪物反向扑撞；分别检查双手盾/盾+副武器、有电/无电、背面/盾顶绕过及友军入阵。
3. 如仍失败，记录盾视觉Body、Pusher、攻击主躯干/口爪和双方Collider的位置及碰撞类别。特别核对动态Pusher与实际视觉盾的偏差、接触Enabled和限制持盾者移动是否被后续动画/物理覆盖。用实际失败路径修正，不通过无限扩大保护区域或传送怪物掩盖问题。
4. 再验原有队列、盾兵推进、玩家bot跟随、转向和门截断归队，确保物理Pusher改动未造成新卡顿/队友阻塞；联机需要双方同版，原有五槽同步保留。
5. 仅在用户继续授权优化时处理记录的架构建议：全局巡逻维护集中每模拟周期一次、同周期PlayerClose检测复用、成员/目标/同步布局集中到队伍对象。它们是建议，不是已承诺未完成实现；现有队列基本正常，不贸然重写。

### 回归工具与恢复提示

- 临时脚本：`%TEMP%\aic_failure_probe.py`；附加测试：`%TEMP%\aic_phalanx_check.cs`（含新增几何/Pusher物理检查）。反编译入口：`%TEMP%\aic_cover_steering_decomp.py`。这些文件不在仓库，若丢失需重新建立，不应误报已运行。
- 编译入口分别设置`sys.argv=['probe','CLIENT','Barotrauma.dll']`和`['probe','SERVER','DedicatedServer.dll']`，读取probe文本、过滤以`config.write_text`开头的行；在`comp=CSharpCompilation.Create`前加入PhalanxCheck语法树，执行后实例化ReflectionShieldPlugin.Initialize，运行PhalanxCheck.Run并Dispose。不要直接执行旧Python脚本写文件。
- 精确恢复提示：`读取项目规则和AGENT_HANDOFF.md，核对当前目录、实际源码和Git状态。保留全部未提交修改，从2026-11-16停止点继续；先确认最新盾牌近战/Pusher修正的实测反馈，再处理下一步。不要重复已完成任务，不用Python脚本直接写文件。`

## 2026-11-15 最新：快捷栏换盾与肩后出生误伤修正

- 第十五轮：用户实测肢体穿入后仍被咬、主动顶怪可放其过盾。MeleeBlocker改为按主躯干→攻击肢体→目标两段顺序检查，避免口爪已伸过盾后漏判；按实际路径长度选首盾。新增ReflectionShield.Pusher.cs，仅DoHoldItem上下文中的反射盾Pusher.MoveToTargetPosition由原生忽略接触瞬移改动态刚体速度驱动+IsBullet，8sim/s、12rad/s限幅；真实前方非友军接触、盾落后goal>.03sim时去掉持盾者正向Collider速度和TargetMovement，保留切向/后退；不改BodyType/碰撞体尺寸/怪物坐标，友军沿原过滤。ShieldFormation.Friendly改internal复用。PushContext struct/finalizer恢复作用域。CLIENT/SERVER编译、实际挂钩、现有回归以及30/60/120Hz真实Farseer静态障碍持续前推不穿透、零dt/速度上限通过；测试首次Factories命名不适配本地fork，改用World.CreateRectangle后通过，非生产错误。仍无完整Husk布娃娃/动画/联机实测，不宣称所有穿模根除。Docs已同步，未提交，无Python写文件。

- 第十四轮：用户反馈Husk/近战生物越过盾直接伤人。新增ReflectionShield.Melee.cs，在Limb.UpdateAttack用实际旋转盾体线段相交重定向到最近已举盾Item，ExecuteAttack补直接调用/网络路径；接触型遇真实盾体/Pusher接触则仅本次UpdateAttack暂用Distance，finalizer恢复Contact，保留原生计时/动作/冷却。XML加damagedbymonsters=true。沿用原攻击ItemDamage（Husk部分为0，不擅自转人物伤害），无电可物理挡，背上/损坏不挡，未接入第三方盾。CLIENT/SERVER全编译、挂钩、几何和现有回归通过；无完整生物实机验收。Docs已记录。源码/测试/文档apply_patch，无Python写文件，未提交。

- 第十三轮：用户反馈队列基本修好，要求复查与实用优化。仅改EscortOrders为单遍历、保持同优先级第一条语义；Fire零散布只查一条射线，非零仍三条，去掉临时偏移数组。未改移动/排序/阻挡策略。CLIENT/SERVER全源码编译、真实挂钩及现有PhalanxCheck/掩体/时元回归通过（包括上一轮双ItemSet配置检查），Python仅内存加载无文件写入。无实机/联机/性能基准。本轮建议记录在Docs/方阵反射盾与盾阵AI.md：全局巡逻维护移出逐AI重复调用、模拟步限定PlayerClose缓存、队伍集中维护成员/目标/同步布局；当前行为稳定不贸然架构重写。保留全部未提交修改。

- 第十二轮：GDF护甲补氧、NPC随机成套装备。Factions/npcsets.xml四个GDF NPC的哨兵装甲内嵌oxygentank（氧气SubContainer是首槽，普通瓶可装）；方阵兵保留原NPC id，在同一npc下新增第二个ItemSet commonness=1，与原PDW方案等权各50%。方案A仍PDW+1枪内/7备用小弹匣，方案B为aic_gdf_forgehammer_shotgun+12枪内/20备用shotgunshell=32总数；两套装甲均带氧气瓶，盾内雷素电池/医疗品等相同。锻锤原配置支持单手。实际HumanPrefab.GiveItems选择整个ItemSet，武器弹药不独立随机。不修改可制造护甲默认内容，不追补已生成NPC。Docs纠正npcset名称及同步槽数量过时说明。源码写入仅apply_patch，Python不写文件。
- 第十二轮验证XML解析、4NPC/5套装甲各1氧气瓶、两套等权/不混弹药、8弹匣/32霰弹及每盾雷素电池通过；装甲首SubContainer氧气兼容和锻锤2×6=12枪内容量/单手槽已核对。temp PhalanxCheck旧Single盾断言改成逐ItemSet检查，便于后续代码回归。不因纯配置重复整套CS编译。无完整游戏生成实测，未提交。

- 第十一轮玩家带bot走两步手向后甩：确认CautionObjective仍可能在近距PlayerEscort接管后Act/MaintainPosture/70优先级改写巡逻/声音瞄准；加PlayerControls让出优先级与子任务。PlayerPosture在动画入口MaintainEscortAim，统一当帧局部准星、Aim输入和TargetDir。新增Holdable.Update前缀（只远程武器）在收集姿态前重申瞄准、AnimController.DoHoldItem前缀对原本aim=true且CanAim且非MovementImpaired的队员传入当前e.AimPoint sim坐标，绕过原生旧SmoothedCursorPosition。未改枪刚体或重建手臂，不覆盖原生伤势/晕/不能瞄准。最终CLIENT/SERVER编译、原生挂钩安装、两个新钩子存在断言和既有回归均通过。尚无完整行走动画游戏验收。未提交，既有修改保留，Python仅只读与内存编译。

- 第十轮用户要求玩家持盾+同组bot“跟随”加“攻击敌人/攻击入侵者”成推进/盾阵。已核对原版CurrentOrders，识别follow/fightintruders/assaultenemy。新ShieldFormation.Player.cs：同TeamID HumanAI、最高有效follow下令者为持盾玩家、同时有效攻击指令，且无更高其它工作，最多4bot；正常重力陆地非磁吸走墙。玩家完全手动、不进NPC成员表，Pose也明确跳过非AI角色，避免玩家被同步槽自动蹲姿。NPC盾阵/巡逻招募排除playerEscorts。
- 近处同Hull无遮挡时bot紧随35队列，静止接敌12/28/70/105槽，首位蹲；原生Attack/射击/换弹保留，HoldAfterAim/ExtendWeapon/Shooting接入现有真实枪口安全检查。跨Hull/隔门/400外用EscortFollow原生GoTo追赶；1500外或收盾/指令变更/失能退出。CatchUp失败可2秒重建；只在未接敌且远离时取80优先级，避免与战斗争抢。已确认bot目标在小队内共享，瞄准使用World坐标转换。
- 玩家盾事件沿五槽同步botReady，玩家槽Ready=false，玩家移动/持盾/转向不接管。原队解散清状态和原生追赶任务。TEMP PhalanxCheck补真实Order/OrderPrefab夹具测试跟随+两种攻击、单独指令、下令者不同、priority0和更高wait情况。Python无文件写入、源码/测试apply_patch。尚无完整玩家带队游戏/联机验收。
- 第十轮CLIENT/SERVER全源码编译、实际挂钩安装和原生Order组合测试通过；保留真实枪口、墙、队友阻射与旧功能回归。释放被切为玩家的bot时也不清玩家蹲姿。未提交。游戏中具体射击/队列/门权限和多人交互未完整验收。

- 第九轮：用户指定双手盾0.8、单手0.4、取消队尾等待、门截断释放队员尝试开门归队。XML OnActive .75改.8，GripSpeed .8改单手乘.5，禁跳保留；移除PatrolWait/等待字段/排头等待分支。队伍原有巡航80%最慢成员限速保留（额外巡航控制，不是装备基础速度）。
- 新ShieldFormation.Return.cs：释放HumanAI队员且原警戒队有效、同潜艇1500内时暂留15秒ReturnIntent/队员名额；CautionObjective新ReturnToColumn原生AIObjectiveGoTo子任务（IsFollowOrder、70距离、同潜艇室内ExtraNodeFilter允许跨相邻Hull、getDivingGear=false、不出舱），原生开门/权限处理。失败2秒再试；同Hull、距排头≤120且Unobstructed后恢复密集队列。解散/接敌/过期/失能/切玩家等取消。返回中排除被新队招募、建队与沙包抢控制，名额计入最多4后排；清场清returning。
- 此轮只用apply_patch写源码/测试/文档；Python只读加载和内存编译。尚无完整门场景/联机实测。第八轮等待测试已替换为取消检查；新增实例化原生ReturnToColumn配置与XML .8检查。
- 第九轮最终CLIENT/SERVER全源码编译、原生挂钩安装、既有回归及ReturnToColumn真实构造配置检查通过。原测试裸Character缺AnimController导致CloseEnough getter失败，补齐测试夹具后通过，未改游戏逻辑来迁就测试。未提交，保留全部既有修改。门按钮/权限/跨Hull实际归队仍需游戏场景验证。

- 第八轮用户报盾队走一段停住，要求对照原版跟随。已读本地AIObjectiveGoTo及反编译AIObjectiveManager/SteeringManager：原跟随repeat=true、IsFollowOrder、基础80~100停靠+多人倍率最多4、水平>500/垂差>100可跑（ForceWalk覆盖）。Reset仅清steering不是ResetPath。未替换成宽松GoTo，因为当前保留35密集槽。
- 修ShieldFormation.Patrol.cs：地面到达从距离平方<30²改水平≤30/垂差<100，配合选点同样垂差，防站在低路径点上方永不完成；LeaderProgress3秒无进展重选，失败点排除5秒；电击眩晕暂停。排头80%最慢可行动步速巡航、后排取消同速上限以便追赶，停稳后仍同速；只真落后槽位>120才限时等2秒+3秒冷却，忽略前出或失能慢速队员。停止每.5秒无条件Compact，只成员变化/转向重排。
- 发现并修复旧PatrolMove在HumanAI.Update后再次ApplyMovementLimits：原方法会重复乘currentSpeed并Calculate/ResetSpeedMultiplier，导致减速丢失。PatrolLimitedSpeed只读ApplyTemporarySpeedLimits和已计算SpeedMultiplier，不再重复消耗叠加；原生路径和近距精确速度都用最终限速。保留所有未提交修改，Python只读/内存编译，源码/测试apply_patch。
- 第八轮CLIENT/SERVER编译/实际挂钩/现有回归通过。temp PhalanxCheck新增原生ApplyMovementLimits(.75减速,速度2)第一次=1.5、旧二次调用=2的复现及新读取保持1.5；路径点高度60正确完成/160不同层拒绝、等待限时/冷却、30/60/120Hz双向4人追赶模拟通过。网络故障后重跑CLIENT确认成功。不是完整布娃娃/地图/联机实机验收。Docs已同步原版差异和新现状。

- 第七轮用户要求击杀后警戒、盾队背后接敌共享仇恨/火力手后退射击/盾兵前压、切人Y选择恢复：Cautious.RecordKill钩子延长击杀者和仍目标死者的HumanAI20秒警戒，死目标不再算Fighting/LastSeen.Alerted；InvisibleKiller.WitnessKill仅给ContinueAlert不共享射手。新ShieldFormation.Contact.cs从已识别成员目标转换巡逻队到Capacity4后排Group，ShareConfirmedContact后通过原生AddCombat建战斗；清掉阻止新目标的旧攻防Combat（原生AddCombat对300内目标保留旧敌人），不干预其它目标。原战斗盾队后方新目标也立即Reposition。前沿Plan、双手盾跑步入位；后排退向新前沿后侧、保持瞄准且移动中可经过真实枪口检查开火；不穿友军。最多五人同步槽由3改5，需联机同版。Target遍历递归目标并跳过死目标。
- SkillWheel以ConditionalWeakTable按角色保存本局binding，ChangeOwner保存/恢复，经过nullControlled也保留；新增temp PhalanxCheck切A/B/null恢复测试。磁盘仍全局默认，不跨存档按角色存。
- 编译发现CharacterSpriteParts.cs现有末尾#endif缺开头，恢复#if CLIENT仅修预处理配对。未改其它渲染实现。第五/六轮未提交修改均保留。尚未完整游戏/联机动作验收。
- 第七轮最终CLIENT/SERVER全源码编译、原生挂钩安装和既有回归通过；PhalanxCheck实际调用SkillWheel.ChangeOwner验证A/B分别选项及中间nullControlled恢复通过。战术转向/移动开火/20秒警戒尚无完整地图实测，不能把编译与几何/状态回归当作全场景验收。未提交。

- 第六轮：用户报同hull生成盲区目标被索敌、队列倒走/朝盾兵举枪/中间空位。OpticalCamouflageAI普通目标的Vision与Human AddCombat/Act也走AcquireVisible（实际朝向+视线，或Recognized记忆）；OnAttacked在未被其它前缀跳过且攻击者非Hidden时记忆真实受击来源；人形EnemyAI的普通目标视觉首次获取也校验RawVisible。非人形怪物感知保留。盾阵Target与Cautious.Fighting不再接受未经视觉确认的普通预排目标。未调低/增加隐匿察觉速度。
- Patrol按物理投影排序Compact，掉员/补员/转向都压紧索引；临时记录随移除清掉。统一TargetDir及Cursor前向，在动画入口也维持朝向；转向重新排槽。近距离同层且CollisionWall射线畅通时用位置误差+排头物理速度控制真实TargetMovement，避免原生路点容差导致挤在同一点；墙/远处仍原寻路，不传送。盾跟随者背盾并尝试原生装备枪，排头仍持盾。Cautious.Fighting补普通未确认目标过滤。
- 第六轮检查：CLIENT/SERVER编译及挂钩/既有回归通过；新增AcquireVisible无视线拒首次获取/记忆保留和实际Compact乱序/掉员/转向测试均通过（temp aic_phalanx_check.cs）。这不是完整角色视锥场景；无完整地图/联机验收。源码/测试均apply_patch写入，Python仅只读加载与内存编译。未提交，保留现有修改。

- 第五轮用户反馈潜行近距离跳条及尸体推进卡姿态：OpticalCamouflageAI.Known不再把隐匿/烟中目标的原生Combat或SelectedAiTarget当识破证据，只认已记录KnownUntil；原StationCombat/Act守门扩到所有Hidden目标，保留非隐匿原逻辑。Cautious.Fighting和ShieldFormation.Target也不接受未识破隐匿预排目标。没有降低察觉耗时/速率。警戒盾队避免附近多盾各立队、清理残留蹲姿、巡逻排头也受KeepShield保护。单舱原AIIdle可能无推进，改当前舱内100~600距离/垂差<100可达原WayPoint巡逻；CautionObjective排头/队员均让出自己的移动子任务。没有可达路径点仍原地，不传送。需完整实机复测；不能只根据用户截图判定已经入队。
- 第五轮CLIENT/SERVER编译、实际挂钩和既有回归通过；临时PhalanxCheck新增隐藏源无记忆不Known、有KnownUntil为Known、记忆过期重新未知测试。测试使用裸对象，不覆盖原生完整目标入队链/地图巡逻，不宣称完全复现用户场景。

- 最新第四轮：双击盾补DraggingItems.Clear和每盾0.2秒QuickUse防重入；单手取消锁水平移动，GetCurrentSpeed乘.8与XML .75合成.6，HumanJumpClimb.Valid和MagneticWallWalk蹬离入口禁单手盾起跳。物品描述更新。
- 新ShieldFormation.Patrol.cs：尸体目击Cautious State.CorpseUntil保留20秒；盾兵原生巡逻+四名已警戒友军密集35间距跟随（总5），最慢成员速度含角色减速统一、掉队等待、跟随寻路/3秒进度退出/电击暂停。不改变战斗驻守两名后排上限。CautionObjective跟随者Drop原巡逻/装备任务，排头Drop换枪任务；战斗发生或警戒结束放弃此控制。无完整游戏地图/联机实测。按最新源码继续，不把旧静止支盾说明当现状。
- 第四轮CLIENT/SERVER全源码编译、盾组件挂钩安装及既有掩体/时停回归通过；这些检查不覆盖完整尸体警戒队列、实际双击交互，仍需实机验证。

- 第三轮用户反馈难成阵/远处误伤/盾兵副武器硬打/快捷盾先上背/友军被盾挡路：移除FormationGoTo最高优先级目标（与保留战斗/招募相冲突），只由Step室内Steering移动；SameFight允许无独立目标友军响应排头；Plan失败但敌人同舰同高度且>180时在当前位置架盾；入位12/保持20。NearbyShield保护扩大到同舱700（玩家仍跳过）。QuickUseItem对盾直接按空手选择单双手，手满尝试收起一件；已持盾则背负。按用户新要求Dismiss重新改为收副手背盾，空闲无目标也尝试背盾。Holdable.OnPusherCollision仅放行友军角色推挤，不改射弹/敌方碰撞。文档同步。此前第二轮“解散保持双手持盾”已被明确替代。第三轮没有完整游戏场景验收，不能宣称实机完全修好。

- 第二轮用户反馈玩家副手大多拒射、NPC收盾：Fire新增非AI角色立即放行，玩家完全保留原版射击；原自定义盾前/方向/友军拒射不再应用玩家。Dismiss不再主动收盾，改收副手并恢复双手。新增AIObjectiveCombat.Equip前缀（原版Equip早于Attack，之前控制太晚），成阵停稳选已持有单手副武器、移动时拒绝原版换枪；有效盾阵期间KeepShield拒绝把排头盾存入非手持槽。玩家不受换装保护限制。实机仍需复测。
- 第二轮CLIENT/SERVER编译、实际挂钩及既有回归通过；PhalanxCheck补充非AI玩家Fire直接放行测试（测试前移除旧CoverCheck强制IsAIControlled=true夹具）。尚未做完整地图/联机实测。

- 已查看用户212900/213505两张截图，源码确认真实错误不是先归咎潜艇移动：QuickUseItem先AttemptToFreeHandsFor/卸盾再TryPutItem；RangedWeapon.Use以AimSourceSimPos作为Projectile.Shoot.weaponPos，原版肩->枪口遇盾兵/盾会退到肩后。前版仅检查视觉枪口不足以避免误伤。
- Grip新增QuickUseItem（客户端）提前准备、AttemptToFreeHandsFor（共用）提前让手。允许CLIENT本地Controlled预测库存变更，不替远端玩家换装。实际客户端/服务器库存协议仍走原版。
- 新ShieldFormation.Shooting.cs：单次Use上下文+finalizer；实际局部muzzle、旋转盾宽度、枪口埋入、肩到枪口墙体、枪口前友军和散布边缘检查。批准后Shoot仅把weaponPos设为既有spawnPos，避免原版肩后退回；不改spawnPos、不扩展飞行IgnoredBodies。附近友方反射盾即使未成阵也走此保护。注意PickBody在距离平方<.0001直接返回null，端点检查采用.02sim段以启用内部fixture检查。
- Formation放宽不同敌方目标但同方向/近邻威胁组队；换目标刷新LastThreat，不立刻解散，2秒短暂丢失宽限。新增人形EnemyAI更新/室内Steering路径，Human仍用PathSteering；外部AI兼容性未实测。
- TEMP aic_phalanx_check.cs新增真实Farseer障碍+实际Projectile.Shoot复现回归，拦截Launch记录位置。CLIENT/SERVER全源码编译、实际挂钩安装、新旧回归均通过；覆盖肩后出生复现/修正、EndFire上下文清理、墙体与枪口埋入拒绝、坐标整体平移和八弹匣配置。Python仅只读加载/内存编译，源码与测试用apply_patch，无Python文件写入。无游戏内最终验收，快捷栏操作与完整盾阵/第三方AI仍需实机复测。全库diff检查存在其它既有文件尾空白，未替用户批量改动。

## 2026-11-14 最新：方阵盾单双手与盾阵 AI

- 用户要求完成上次只建 NPC 配置的剩余工作，明确不得用 Python 脚本直接写文件。本轮源码/文档/临时 C# 测试通过 apply_patch 修改；反编译 Python 只输出到 stdout（PowerShell 保存），编译 Python 去掉 config.write_text 后仅内存运行。
- 新 ReflectionShield.Grip.cs：实际库存单双手转换；两种 CharacterInventory.TryPutItem（枚举槽/索引槽）入口给单手物品让槽，无副手时自动双手；UpdateAnim 阻止单手主动移动，不清物理速度。XML 新增 LeftHand/RightHand，AimPos=0 保持盾竖直。断手/失能不强行重建肢体。
- 新 ShieldFormation.cs：HumanAI 局部共同目标队伍，盾兵即时装备并跑去附近队首，路径检查/3秒无进展退出（stun/低速暂停），距离与推进上限见 Docs/方阵反射盾与盾阵AI.md。两名后排交错蹲站占位；原版战斗 Move 让出，Attack 保留瞄准装填，盾兵移动时不换枪/射击、停稳持单手副武器。真实枪口越盾才允许 RangedWeapon.Use，保留友军阻射；后排原生 HoldItem 姿态前伸20，无弹丸出生点修改/友军穿透。
- TacticalCoverAI.Step 放弃盾阵成员的沙包占位，EndAim 保持盾阵蹲站，避免两个控制器争抢。ReflectionShield 事件同步成员/入位状态，客户端跟随姿态。Remove/Dispose 清理。
- 方阵兵 aic_gdf_phalanx_trooper 已在上一轮添加，本轮未重复：短剑 PDW，弹匣1+7共8，反射盾内雷素电池，其他沿用GDF攻坚兵。
- TEMP aic_phalanx_check.cs 验证安全距离组合、左右/倾斜枪口几何和XML数量；实际1.15.30客户端/服务器编译及新插件安装（包括索引槽挂钩）/既有回归通过。使用 HumanAI.PathSteering，复用现有 electricshock/electricshockwearoff 移动受阻检测；退出阵型时有空间就收盾，避免单手锁移动残留。未实机/联机验收，不应声称任意短枪或角度都可安全射击。

## 2026-11-14 最新：真实后缘再入域缓存推进

- 用户澄清真实再入域循环，要求不反复恢复射弹。ChrononStasis.TryAdvance 沿原方向找最近领域边界，以原生 DoRayCast/BlocksFieldBoundary 检查推进段，无障碍则更新缓存局部位置；有障碍或不再入域则原流程释放。hitscan 的 StoredProjectile 保存只读 StasisQuery 引用，不更新或重发已移除实体；物理弹直接移动 Held 记录并保持冻结。没有临时豁免，没有改变弹道方向。
- DoRayCast 返回私有嵌套类型，采用缓存 MethodInfo/FieldInfo 查询，不能直接跨程序集调用。CLIENT 回归通过，物理测试改为后缘前向再入域仍冻结、关闭领域恢复动量；需实机测试大量 hitscan、掩体与跨潜艇路径。

## 2026-11-14 最新：物理世界锁定报错与截留开销

- 用户实机纳米蜂群报 Cannot set body type when World is locked，栈是 Collision → Intercept → Capture → Hold。已修正：锁定时只登记冻结状态，后续碰撞立即拒绝；World.Step postfix 在解锁后固定刚体，prefix 仍负责离域恢复。Hold/Step/AfterStep 均防锁定，稳定冻结刚体不再重复设置类型、掩码、变换或 ResetDynamics。
- 解冻后 ResetTrack 更新射弹轨迹起点，避免用冻结前旧位置再次扫过领域。每弹即时全领域同步改 ProjectilesChanged，组件 Update 每0.1秒最多合并一次射弹快照；技能开关等 Sync 仍即时。未增加射弹豁免，真实重新入域仍冻结。
- TEMP aic_zero_check.cs 增加 World.IsLocked=true 下 Capture 不改 Dynamic、锁定时 AfterStep 不提交、解锁后固定及随后动量恢复测试。CLIENT/SERVER aic_failure_probe.py 全源编译/实际挂钩/回归通过。未测真实弹幕帧率；hitscan 真正离域再入域仍有原生缓存重放开销，不可宣称完全消除。

## 2026-11-14 最新：实体射弹原物冻结与磁链截留

- 新增 ChrononPhysicalStasis：仅接收 ProjectileActive 且未粘附的实体弹，保留原 Item、速度、角速度、旋转和碰撞配置。冻结位置使用 Sub 局部坐标，临时 Kinematic/无碰撞，暂停 Item 更新与对应延迟效果；离开全部领域后恢复原物理配置和动量。已经结束飞行或粘附的鱼叉排除，不删除重生，不主动解除绳索。服务端事件同步实体冻结快照。
- ChrononStasis 的缓存生成路径现在仅用于 hitscan；去掉通用白/青亮线兜底，保留原射弹粒子绘制。磁链自定义穿刺/抓取增加领域边界冻结阶段4，离域恢复剩余伸出过程；已经抓住的领域内目标暂停拖拽。
- TEMP aic_zero_check.cs 增加实际 Farseer 原实体冻结、固定位置、离域速度/角速度/碰撞恢复、粘附与结束飞行排除回归。aic_failure_probe.py CLIENT/SERVER 全源编译及挂钩/回归通过。尚未实机验证鱼叉绳索、磁链交互和联机同步；不得把编译回归当作游戏验收。
- 本次涉及 ChrononPhysicalStasis.cs、ChrononStasis.cs、ChrononFreeze.cs、MagneticChainPack.Combat.cs；所有既有未提交内容保留。

## 2026-11-14 最新：故障前倾平衡姿势与放射特效

- 已查看用户两张本地参考图235642（手绘目标）/235823（游戏旧效果）。ChrononFailure只改故障姿态和绘制；原阈值/解除/闪避逻辑保留。
- SettleTime从.18延至.28秒，冲击改为表面前向1.8+上向.8速度，削弱原角速度，不再整身5速度+相反旋转自由翻飞。Begin缓存原表面角/facing；stage1服务端BalancePose逐帧MoveToPos/SmoothRotate+HandIK/FootIK，躯干前倾.38弧度，双手前伸错开高度，腿长83%投影微曲，跳过断肢。stage2仍原冻结/服务器姿态同步，不重建肢体。
- 长折线从6条6段改4条24段，245~345显示单位，宽度减小，确定性hash粗折点+细噪声，不再规律正弦锯齿；方向沿表面前向扇出。32火花角度分层随机、半径独立随机，共同计时径向散开，移除黄金角/循环半径/统一下坠造成的螺旋感。仍随Sub坐标冻结至卸包。
- aic_failure_probe.py CLIENT/SERVER编译/挂钩/既有物理与时间场回归通过，无完整人物姿势或新绘制实机验收。

## 2026-11-13 最新：时元背包受损、失衡冻结故障和背包闪避

- 用户要类似其他背包射弹碰撞、传送包耐久、受损低概率误触发所选技能，低于10%一次小爆炸/冲击眩晕/失衡冻结，橙黄细尾粗头折线和残余火花固定直到他人卸包。另要求时元闪避过滤背包命中。
- 新ChrononFailure.cs组件/插件，XML health100+damagedbyprojectiles/explosions，复用BackpackHitbox。SetCondition前后检测真实下降，穿戴时默认5%（已告知用户）；SkillWheel选择时元技能发送ChrononStasis Request mode3，SelectedSkill可存档，FaultRelease沿用资源/施放条件。
- FailureTriggered/FailureLatched可存档。首次<10% Begin，停止dash与zero，小爆点aic_chronon_failure_blast原背包碰撞中心，range90/explosiondamage5/itemdamage0/structure0。显式前上方velocity+5与肢体角速度，SetStun3；.18秒后stage2，ChrononFreeze.NeedsFreeze并入Holding。ItemUpdate冻结分支仍更新ChrononFailure，让卸包解除。ReleaseFailure恢复bodyType并清除故障保存动量；ClearFailure恢复原眩晕并再次清余速，修复耐久不解除，卸包清除特效。
- 绘制为6条6段橙黄渐变折线与32火花短线，专用固定时钟（没有暂停全球粒子）；原点Sub局部。服务器阶段事件同步冻结的Collider/未断肢位置角度，客户端应用后重新Capture。新Draw postfix、SetCondition和两种Projectile命中入口挂钩。
- EvasionCloak新增IgnoreBackpack调用同一Decide缓存，主动dash及静止躯干概率也保护背包；无额外掷骰。主动dash期间SetCondition前缀阻止服务端降耐久，正向修复/客户端网络包正常。ChrononPack.Stop改internal供故障停止。
- TEMP aic_failure_probe.py（基于zero probe）已验证CLIENT/SERVER最终全源编译、真实新挂钩和XML100耐久/5%/爆点不伤物品。zero_check增加真实Farseer姿态固定及ReleaseFailure恢复Dynamic且无残留速度。无实际游戏故障动画/联机搜身验证，不能声称已验收视觉。

## 2026-11-13 最新：移动 hitscan 与内部出射统一凝固

- 用户澄清重点是移动+hitscan，不是阔剑特例；随后明确要求内部向外射击也凝固。通用ChrononStasis.Entry现在起点在领域内直接截留，包括施放者子弹，删除上一轮Track.Outgoing豁免。没有按武器标识分支。
- 查到ReleaseAt原来的Direction*2前移会把刚离域的缓存hitscan推回领域内部，旧内部出射规则继而放行。现恢复点不偏移，圆相交double稳定近根，ReleaseOutside加.5显示单位容差防静止边界浮点抖动。曾尝试重放标记但因最新统一规则完全移除，没有保留replays/MarkReplay/StoredProjectile额外参数。起点相同的零长度LaunchProjSpecific不调用。
- TEMP aic_zero_check.cs补后退1显示单位的hitscan重入、内部起点截留、360方向50,000显示单位长射线在100,000世界坐标的精度（输出float容差.02），固定点.1显示单位边缘抖动仍保持。原计量、坐标、权限测试保留。客户端和服务器全源编译/回归/实际挂钩均通过。未游戏内交火验收。

## 2026-11-13 最新：零状态漏弹、碎片拼合与冻结搜身

- ChrononStasis边界前DoRayCast原先Count>0即拒绝，误算射手忽略体；改BlocksFieldBoundary复用native忽略规则（私有方法缓存AccessTools委托、hits FieldRef，避免离线运行MethodAccessException），排除Sub代理，真实墙保留。移除128发即绕过限制。Track记录Sub局部位置/发射时所在领域Outgoing，展开阶段按完整半径记出射豁免；其他被移动场覆盖的实体弹可在内部截留。OnProjectileCollision前补高速弹截留，hitscan采用原生实际HitScanMaxRange。没有引入全局射弹轮询。
- ChrononFreeze在原生CanBeDraggedBy/IsInventoryAccessibleTo postfix开放冻结目标G搜身；保留IsDraggable、可用手、活体物品栏限制，外层原生CanAccessInventory仍处理锁/距离/视线等。没有改昏迷或犯罪机制，解冻后原权限恢复。
- SonicRefraction前缘从120小片改12单元/24大三角，.55秒从散到拼合，侵入环带30显示单位；内部改85间距固定Sub局部/世界网格，静止位置朝向，领域移动只显露前方/退出后方。后缘扩散保留。
- TEMP aic_zero_check.cs补原生忽略碰撞/真实墙/Sub代理、展开阶段出射豁免、129发仍检测、冻结/解冻物品栏权限门槛。客户端及服务器编译/回归及实际挂钩均通过。无实际渲染或游戏内G交互验收；不能声称漏弹彻底实测解决。

## 2026-11-13 最新：漂移者模块 / 零状态

- 用户要求时元背包单模块槽，splitgren 图标漂移者模块，Y 一级并列时间护盾/时间凝滞/安装后零状态。Items/chronon_pack.xml 已改，图标原始512×512复制 Items/drifter_module.png，filelist既有注册足够。SkillWheel删除旧单一时间场入口，三个动作 timeshield/stasis/timezero，共用既有唯一Q绑定；XML旧FreezeMode勾选移除。
- ChrononStasis新增zero模式，Q开关，动态中心随caster；复用ChrononFreeze冻结其他单位。shots/marks现在各存潜艇局部位置与各自Sub，静止子弹不随施放者移动；ReleaseOutside逐发离域释放，结束释放剩余。原护盾/定点凝滞/NPC行为保留。网络Request由bool改byte模式，状态增加zero标志及每mark的Sub。重新开启零状态不受.45秒碎裂视觉阻止。
- DrifterModule新组件：Charge60、Exhausted和RecoveryDelay可存档，消耗2/s，普通停1秒后恢复1/s，可带余量立即重开；耗尽即恢复1.5/s，回满前锁定。模块自带计量而非背包，拆卸不重置，服务器.5秒同步；失能/死亡/卸装/损坏停止并释放。ChrononFreeze允许冻结装备上的模块时钟继续。背包DrawHUD及轮盘动态说明显示计量。
- SonicRefraction复用时间场折射，零状态前弧120片，后缘22片/.08秒、寿命.8秒，固定Sub坐标扩散；停止时保留.45秒碎裂。未实际渲染验收。
- TEMP aic_zero_probe.py + aic_zero_check.cs：两端全源编译、实际Chronon挂钩、30/60/120Hz计量/延迟/重启/耗尽锁定/40秒回满、出入射边界、排除caster、固定Sub坐标/移域单次释放、单位离域验证。生成回放用记录替身，无实际地图/网络/视觉验收。文档 Docs/时元背包与漂移者模块.md。保留所有其他未提交修改。

## 2026-11-13 最新：APS需求纠正为原生命中/爆炸+连线

- 用户明确要求外壳像碰撞体被合格弹命中，触发弹药自己的爆炸，并从护甲连线；不要吞弹。ApsTestArmor已改非传感器圆壳，撤回接触表轮询与手动移除/Intercepted登记。
- ApsTestPhysics.Contact对合格弹return true跑原生OnProjectileCollision，弱表记录碰撞批准（物理响应停弹后Handle不可再因速度0拒绝）。BeginImpact合格时跑原生HandleProjectileCollision；postfix成功Flash；finalizer恢复线程上下文。ItemComponent.ApplyStatusEffects作用域prefix给UseTarget补护甲Entity并设worldPosition为真实射弹交点，使APHE的target=UseTarget爆炸能按原定义触发。原生Attack对Item仅受原DamagedByProjectiles规则，不给护甲新开标志。
- Hitscan爆炸弹仍插首个圆壳进入点，普通射线/AI视线过滤不变。护甲实现IServerSerializable，成功命中0.15秒白蓝线，服务器同步lastImpact；同甲显示最近一条线；无闪光不Begin/End。
- Docs/APS测试护甲.md顶部说明当前模式，旧段落标历史。40mm爆炸半径300>拦截200会真实波及角色，未加免疫。无实机爆炸或联机视觉验收。TEMP aic_aps_native_probe.py+check.cs（真实三弹XML、普通弹放行/遮挡、native入口允许、停弹批准、UseTarget交点、无手动删弹、视线后方墙体）CLIENT/SERVER均通过。

## 2026-11-13 最新：APS不拦截回归修复

- 用户实测40mm、微型导弹、GDF穿甲爆破弹全不拦。已复现：Projectile.OnProjectileCollision传感器拒绝返回false会清IsTouching，初版只读IsTouching导致漏检。移除该要求，仍按宽相位对+精确半径筛选；原生两碰撞入口遇壳直接armor.Intercept，在物理回调即标记/排队删除，随后该Item任何原生碰撞拒绝，避免延迟删物前命中。
- APHE实际hitscan=true（GDF军用武器.xml），原先明确排除。现DoRayCast postfix仅爆炸Hitscan向原结果加首个圆壳进入交点（反射缓存HitscanResult五参构造），排序与最大命中沿用native；HandleCollision外壳成功返回true计命中。壳内发射不加交点；普通弹不加。Hitscan不做穿戴者相对速度筛选，实际Entry已判进入。原视线透明过滤保留。
- TEMP aic_aps_check.cs接真实Projectile原回调重现IsTouching=false且ContactList仍有对；原来的裸物理测试不足已在文档纠正。实际40mm/导弹/APHE XML分类、原生移除队列、遮挡拒绝(此段ClearPath桩)、已拦截后续碰撞拒绝、真实HitscanResult插入/最大命中结果等CLIENT/SERVER均通过。无实机交火验收。源码仍ApsTestArmor.cs，无武器XML改动。

## 2026-11-13 最新：2米APS测试护甲

- 新物品Items/Equipment/aps_test_armor.xml（filelist已注册），aic_aps_test_armor，复制GDF哨兵生物危害防护装甲现定义/贴图，原护甲不改。ApsTestArmor/ApsTestPhysics在CSharp/Shared/Equipment/Armor/ApsTestArmor.cs。
- 穿戴OuterClothes时单圆半径200显示单位Kinematic传感器，mask只Item/Projectile，Category Wall|ItemBlocking；不推挤。只读外壳ContactList、按Item去重后一次Candidate，无全局射弹登记或扫描。候选非Hitscan Projectile/Throwable、同Sub、未装入容器、距离≤200、相对靠近、弱缓存prefab XML原生Explosion定义；ClearPath躯干至目标拦墙/平台/门。满足条件服务器排队删除，不扣耐久或Use引爆，无概率能耗冷却。
- CheckVisibility/PickBody/PickBodies保留原predicate且排除外壳，Projectile两碰撞入口拒绝外壳响应、DoRayCast排除结果；回合/脱下/死亡/损毁清理。无实例射线fastpath。跨艇不拦、纯自定义爆炸和高速跨帧穿区未覆盖，尚无实机交火/联机。
- TEMP aic_aps_probe.py+aic_aps_check.cs，1.15.30 CLIENT/SERVER编译、原挂钩共存及新APS真实Farseer传感器接触/普通弹不减速/原墙保留视线及多射线/爆炸分类缓存/去向/碰撞拒绝/清理通过。文档Docs/APS测试护甲.md。保留所有旧修改，无提交。

## 2026-11-13 最新：VCE APS只读调查

- LocalMods VCE1.3.5无APS；工坊3606054332 VCE1.5.3 APS.dll已反编译到TEMP/vceaps_*.cs。非hitscan Shoot和Throwable.Use登记全局表，移除事件/回合清表；不按爆炸类型筛选。每APS每Update ToDictionary复制并全表查，尺寸向量长度/速度/质量/接近点积/LOS。LastCheckedTargets>10整表清，非时间冷却。自身Use/拦截Explosion在成功率抽取前；字段probility。
- 九州Re本地/工坊均未找到APS配置；实际为JZF九州前线3443540295 items.xml656附近，且嵌在Wearable内，未实机验证实例化。不可声称九州Re自己实现了APS。调查文档在LocalMods/Docs/VCE_APS与九州系配置核对_2026-11-13.md，无性能实测/未改代码。

## 2026-11-13 最新：撤回激流准星、NPC掩体独立分享

- 用户要求撤掉刚写的准星：已删除新增 TorrentReticle.cs；原激流 XML/Lua 未修改。AFE2 PAK 索引加密，未提取后卫准星原材质/曲线。
- 分享源码在 LocalMods/Docs/NpcCoverShare_Package/NpcCoverShare，独立 namespace NpcCoverShare.Components、NpcCover 组件、npc_sandbag_cover 物品与 npc.cover.share Harmony ID。主mod原掩体保留，未抽走或改动。
- 仅三个C#文件、沙包XML、filelist/ModConfig。移除隐匿来源、压制减免、烟雾警戒、AIC装备运动/狂暴/搜索依赖；本地目击位置保存用于死角检查。弹空后撤用原版蹲行，未携带ActiveCrawl。双人槽/后方待命/寻路失败/电击暂停/友军挡枪与原生射弹内部放行保留。
- 分享包包含中文README、技术说明、实机验收清单；本机1.15.30.0独立CLIENT/SERVER编译及15挂钩安装/卸载均通过。未实机地图及联机验收。不要同时开AIC与独立包争用NPC移动。压缩包为LocalMods/Docs/NPC掩体_技术分享包_2026-11-13.zip。

## 2026-11-13 最新：棱镜无形杀手延迟射击、击杀目击察觉

- InvisibleKiller挂BatteryHitscanWeapon.Use外层，BeforeUse跳过同武器同人的内层base.Use重复捕获。DeferProjectile保存当前Shot并Queued++，生成回调绑定Projectile且幂等Queued--，BeforeShoot恢复该Shot，Launch沿用映射，Update在Queued未清零前不提前判失败；30秒原超时保留。取消生成回调释放计数。
- PrismNativeHitscan主束/PrismSplit子束均传递同次Shot，避免异步子弹重新判断隐匿。BaseShotMultiplier剥离命中过程中临时2倍，防止折射再次叠无形杀手倍率。射弹仍走原生Shoot/Attack/伤害/穿透。
- 符合无形杀手的真实死亡触发WitnessKill，Shot.WitnessedDeaths去重，近战EndMeleeImpact与普通AfterHit共用。仅敌对、启用、未失能AI、同艇、RawVisible实际视野看见受害者的目击者。KillClue按现AwarenessCapacity2增加0.4/2=20%察觉，最多推至95%且不降低已有进度；不赋KnownUntil、不直接播报射手，HearSound地点用死亡现场。原恐慌/秒杀仇恨抑制保留；击晕/濒死但未死亡不加此目击量。
- CLIENT/SERVER编译及实际挂钩通过。TEMP aic_cover_check.cs增加延迟Shot上下文恢复、回调幂等、子束继承与取消计数测试，SERVER通过；仍未实机秒杀/察觉条验收，无提交。

## 2026-11-13 最新：W/S上拉躯干滞后回归修正

- 用户截图反馈上一轮后W/S上拉腿髋与躯干重叠。GrappleWallPose.SupportBody局部Support对非waist按wasWinch分流：W/S恢复之前MoveToPos(target, head5/torso10)，普通模式继续FollowBody相对速度支撑。原因是collider→waist刚性约束即时牵引而上身35/7弹簧会滞后；不再将普通施力模式支撑共用到刚性收绳。
- 保留双腿方向稳定、普通贴墙受力及winch绳长约束。CLIENT新增普通力质心+原winch多频率多质量回归和运动挂钩通过，未完整人物视觉验收；未提交。

## 2026-11-13 最新：钩锁普通拉力模式下降与悬挂姿态

- 用户反馈滚轮拉力模式上升折腿、0.25g下降扭曲且慢/侧倾。GrappleWallPose.SupportBody原MoveToPos改FollowBody：位置误差35+碰撞体/肢体相对速度7，60加速度限幅，肢体受力与collider反作用力成对，避免姿态控制给全身外加托举/阻尼。waist仍由原RevoluteJoint连接collider；空中补双腿/脚朝下的SmoothRotate（mass×12），排除断肢/disabled，不动武器手部。
- 普通贴墙模式不再把multiplier转固定lengthRate=-2×multiplier。MoveOnWall额外forceMultiplier分支：只校正墙面法向间距，拉力沿壁切向施加、保留重力；不套用winch的固定升降速度和重力抵消。普通模式墙面上身姿态同用FollowBody；W/S墙面原姿态保留。
- CLIENT全源码及原winch Farseer30/60/120Hz、mass1/80/1000、固定长度/松绳/摆荡/移动锚点/释放回归和真实运动挂钩通过。新增TEMP aic_grapple_force_probe.py双体内部姿态力+0.25g向上拉力测试：2秒质心速度匹配-0.75g×2，整体同速时姿态阻尼为0；SERVER编译/新增及原回归/挂钩通过。无游戏动画实测，不能声称折腿完全视觉验收。未提交。

## 2026-11-12 最新：烟雾警戒接入共用掩体

- CautiousInvestigation.TryCoverWatch只暴露已有SmokeFocus/FocusWorld记忆（最近2秒、Focus存在、同艇、无声音注意转移、IsCautious），不是烟中角色坐标。
- 新TacticalCoverAI.Watch.cs：Watching状态与共用Reserve/Valid/Arrived/Hold/Move/Failed；4米内最多8候选、路径≤6米、SmokeObscurant.Blocks验证直线与原生路径各段、途中1秒重验，目标保持150距离且不越过观察点。满位则原警戒，不新增候补队列。到位蹲伏、朝Focus瞄准、持续清Shoot；不进入战斗DeadAngle计时。
- CautionObjective掩体接管时Drop巡逻/原approach；MaintainPosture不再将走向掩体的单位定住。目标战斗确认在Step及Think均原槽转战斗，防止Think先释放。战斗Pick满位且中心路径安全时可释放一名Watching者占位（仍须候选友军占用条件）；警戒低优先。
- CLIENT/SERVER编译和既有15掩体挂钩/物理回归通过；新警戒路径与状态交接尚无完整地图实测。Docs已更新；未提交，保留修改。

## 2026-11-12 最新：轮盘选中样式与点击绑定

- SkillWheel开关启用/快捷主动技能选中共用淡白透明扇区（RGBA235,240,245,155，悬停alpha200），半径1.025倍，图标43代替38；删除勾和Q角标。未启用悬停保留蓝灰样式。
- 左键主动技能直接保存唯一binding，另一个自动替换，不再点击后按Q绑定；点击不施放，轮盘外Q才调用原技能，Q/mouse latch仍保留。删除多余selected状态；中心提示及Docs已更新。
- CLIENT全源码编译、13轮盘挂钩、输入阻断与子弧等现有夹具通过；未实机视觉验收。无提交。

## 2026-11-12 最新：隔层掩体死角、友军挡枪站起

- TacticalCoverAI.Aim EndAim在恢复线程上下文后，对有效内侧Holding取消原生友军挡枪的allowCrouching=false/standUpTimer=5，并Hold；不放行友军射线。原生DLL已核对这两个字段在Attack拒射时赋值。外侧Waiting、撤离、失效不干预。
- DeadAngle每0.5秒对驻守检查一次地形射线（头部→可见目标位置；看不到则LastSeenSearch.TryLastSeen取HasLastSeen快照）。只墙/level/platform及Door，不沙包/人物；连续4秒地形阻挡Failed并NextPick延迟4秒，交还原生战斗/现有搜索。无历史目击则不取隐藏目标当前坐标，因此未见目标情况下不触发此分支。计时换目标/畅通/释放重置。
- Pursuing fallback现在适用于所有已有Cover，不只Waiting，减少原生战斗→搜索交接导致释放。尚未证明用户报告的每次释放都由友军挡枪产生，不夸大结论。
- CLIENT/SERVER全源码编译、15处掩体挂钩和既有物理/压制/方向/濒死占位/路线/匍匐夹具通过；本次死角计时与EndAim真实驻守动画尚无完整地图实测。未提交，保留全部修改。

## 2026-11-12 最新：濒死占位、敌侧路线与匍匐劈叉修正

- TacticalCover.CanOccupy明确Vitality>0且非死亡/失能；Reserve与每帧Configure清失效槽，TacticalCoverAI.Eligible共用，短暂Stun正常保留。原生IsIncapacitated不等价Vitality≤0（AlwaysStayConscious例外）。
- 增加EnemyClearance默认200显示单位；进入/补位Reachable检查SafeApproach（不越过已知敌人方向平面，线段最近距离不低于min(起点敌距,200)），遍历原生path.Nodes验证各段；接近途中再检查。只当前已知Enemy，不新增全角色扫描，不是“掩体必须夹在敌我之间”。撤离路径不套用进入检查。
- sandbag_cover.xml Body220×130改300×180，贴图323×195、scale.52不变，实际156×93.6。旧存图配置需实机核对。
- 用户途中追加压制匍匐劈叉。ActiveCrawl.Prone识别Level2或LowPostureCollider.Suppressed（排除独立滑铲/冲刺/喷跳/磁吸），AnimationStep也捕获压制入姿。UseCrouchIdle覆盖压制，避免原生静止蹲姿两脚±0.35与100扭矩。ProneFeet同时挂实际Ragdoll.MoveLimb及HumanoidAnimController.FootIK，同目标髋后0.72×scale，移动小幅0.07交替、0.05抬脚，静止双脚同目标，0.45秒平滑；不Teleport/重建肢体。一级跪行stride也乘movement，静止不再留固定跨步。
- TEMP aic_cover_check.cs补健康夹具的真实vitality=100及第三角色Health（旧裸对象0活力不再能预约），新增零活力释放/拒绝、路线几何、匍匐双朝向测试。aic_cover_probe.py安装ActiveCrawl真实挂钩，CLIENT/SERVER编译与原生夹具通过。首次MoveLimb继承方法挂钩失败已改明确Ragdoll声明方法并复测通过。无完整地图/联网/动画实测，不声称已视觉验收；未提交。

## 2026-11-12 最新：隐藏轮盘已接管的原装备开关

- SkillWheel新增 CustomInterface.UpdateHUDComponentSpecific 前后挂钩：先恢复上帧可见性让原生属性/信号更新照常执行，之后仅隐藏当前玩家已装备AIC且DrawHudWhenEquipped的有标签按钮/开关（与轮盘ControlLabel共用识别），无其他可见控件则隐藏GuiFrame。混合文本/数字控件、编辑器和其他mod不隐藏；Dispose恢复所有记录。
- 原XML、控件回调及网络同步保留。轮盘现13处挂钩（掩体现15）。TEMP aic_wheel_probe.py CLIENT全源码编译、实际挂钩安装/卸载与既有输入/子菜单回归通过；未实机验证布局。用户本次仅要求去掉重复开关，未改其他玩法。

## 2026-11-12 最新：掩体射击、磁链与冲刺方向

- 保留全部未提交修改，无提交。TacticalCoverAI.Aim.cs 新增原生 Attack 上下文，友军避射 PickBodies 起点改实际枪口，并仅在真正查询时清除旧 isAimBlocked；仍避让枪口前方友军。原生 DLL 确认旧标记只在 Reset 清除，可残留影响追击距离。驻守时拦截 Combat.Move，保留 Attack/换弹；后方 Waiting 站定射击，保留 LastSeenSearch.Pursuing 记忆。当前15个掩体挂钩。
- 用户特征：无掩体空地不摆动、对面有掩体才摆动。已处理驻守与原生射距移动竞争，但没有实机场景复现，不能宣称完整根因已证实或所有抖动均修复。两人前后实际射线是否仍碰到友军手臂需实测，不能一律放行友军。
- MovementState.Frame/Along统一当前碰撞体局部坐标；焚风冲刺、ChrononPack速度和距离、ChrononPack障碍射线/闪光/拖尾，焚风滑铲姿态/减速、冲撞范围/击退/减速/闪避速度与折射盾均跟随转向；磁吸行走不覆盖冲刺/滑铲的切向速度。FoehnJetJump仅改冲刺/奔跑尾气方向，常规喷射跳跃和重力刹降未重做。
- MagneticChainPack玩家输入转局部方向到世界，AI既有世界向量不再旋转；绘制根、折叠形态、平滑末端改躯干局部坐标，真实锚点转换后仍固定世界。悬挂姿态使用磁吸Active/Drifting的PoseFrame，极近攻击回退方向也改局部Right。
- 实际DLL全源码CLIENT/SERVER编译及15挂钩、既有掩体/压制物理夹具通过；新增枪口/旧挡枪标记/上下文清理、水平/墙/天花板/斜面方向测试在TEMP aic_cover_check.cs。无完整游戏/联网实测。Docs/沙包掩体与掠弹压制.md已更新。

## 2026-11-12 轮盘子弧、两人掩体与缺弹后撤

- 用户实测要求二级菜单以一级扇区方向为中心均分，最小45°；SkillWheel新增ChildArc/ChildSector，绘制与命中共用部分圆弧，跨±π也正确。现有菜单最大三项；超过八项的数学上限仍按整圈均分，后续若出现此配置应分页。
- TacticalCover单Occupant改两固定Occupants槽，Reserve/Unreserve/PositionFor，内侧中心偏移最多±14显示单位。TacticalCoverAI优先空位，满位在友军掩体背向已知敌人外侧错位待命，不射击；有空位每秒检查路径后补位。无路径仍排除，不传送。
- 既有驻守在LastSeenSearch.SearchingFor期间保留，不因临时搜索一起前出；敌人临时收枪也不当成明确近战。近战/失效威胁仍释放。
- 原生ItemComponent.IsEmpty识别缺弹，记住暂时收回库存的原远程武器；验证后方路径后单独释放自己的占位，ActiveCrawl.SetAILevel进入2级匍匐，后撤到位移除自建GoTo，让原版补弹；恢复远程武器后还原先前姿态并重新选位。常规空手/近战不会因此获得入掩体资格。
- %TEMP%/aic_cover_check.cs改双槽并加容量、保留另一位置、外侧点、原生缺弹与后撤状态测试（路径/爬行动画在状态测试中模拟）；aic_wheel_probe.py加父方向对齐/45°保底/弧外不命中。CLIENT/SERVER均通过；完整地图和动画仍待实测。原MeleeWeapon泛型在原生夹具触发internal访问，改检查组件类型名避免LuaCs字符串扩展初始化副作用。

## 2026-11-12 技能与装备轮盘

- 用户指定长按 Y、主动技能一级、装备配置悬停二级、槽位图标（多槽潜水服优先）/武器物品栏图标，点击主动技能后 Q 绑定，轮盘内 Q 不释放。新增 CLIENT SkillWheel 插件，半透明圆环扇区、悬停反馈、12 Harmony 输入/绘制钩子；原生槽位图标，程序生成扇区贴图并缓存。
- 接入召回、时停、磁链、推进包原 Q 输入，取消打开菜单时待释放的召回/时间场；Q 绑定按 prefab+action 本地保存，关菜单必须先松 Q。其他装备配置复用 CustomInterface 原控件回调/网络，不另改服务端逻辑。
- active_backpacks.xml 三个主动开关添加 aicwheelaction；Lua/Autorun/ActiveBackpacks.lua 删除旧按文字触发 Q 逻辑，保留 Hook.Remove 清理。新增 Docs/技能与装备轮盘.md 并索引。
- CLIENT/SERVER 全源编译与既有回归通过；临时 aic_wheel_probe.py 额外验证实际 12 钩子安装/卸载、角度选择、菜单内输入抑制、召回取消、关闭后 Q 锁存。游戏未运行，UI 实际显示和完整联网操作未验收。没有提交或重置已有修改。

## 2026-11-12 电击中断掩体入位修复

- TacticalCoverAI 将短暂 Stun 与路径失败分开：Step、BeforeAnimation、Think 统一保留有效预约并重置移动计时，不维持蹲姿；Pick 不抢夺仍有效的眩晕预约。死亡、昏迷及其他资格失效仍释放。
- electricshock >= 40（原版抽搐阈值）或 electricshockwearoff > 0 时继续尝试移动，但不累计两项卡住超时；残余低强度电荷不豁免。没有改动原版 aff 或扩大入位范围。
- 双端编译和既有 12 钩子/掩体原生夹具通过；新增电击阈值、恢复期与双计时重置探针。完整地图电击后入位及联网仍需实机验证。

## 2026-11-11 近战入掩体及蹲姿输入修复

- 用户实测近战单位进入后站着卡住。根因一：Eligible/Valid此前只限制敌人持远程，现也要求使用掩体的AI自身实际手持远程；切近战/空手释放控制。根因二：SetInput(Crouch,true,false)实际是hit=true held=false，已改命名参数hit:false held:true，Run同修。
- Arrived水平中心限制保留，垂直允许站立中心高于沙包60显示单位，以便先进入蹲守再降低身体；避免站立中心不在矮碰撞体中永远无法开始蹲。新增HumanoidAnimController.UpdateAnim前置Last，在最终动画消费前重新维持已驻守单位的蹲姿和静止；位移出中心仅退出Holding留预约回中心，不直接弃掩体。
- 双端编译/12实际钩子/既有原生夹具PASS，新增无远程武器不可占位断言；实机动画/战斗仍待用户验证。旧记录11钩子已过时。

## 2026-11-11 沙包中心蹲守与前出射击反馈修正

- 用户明确问题是“在掩体内站起、前出到空地、再蹲下射击”，不是蹲伏输入残留。TacticalCoverAI到达水平中心容差由体宽30%改6显示单位，已驻守12单位滞回；GoTo CloseEnough25→5。移动时HumanAI也由本系统覆盖最终原版寻路转向，避免Combat射击距离移动抢GoTo。驻守直接写HumanoidAnimController.Crouching=true（原版HumanAI此前每帧用shouldCrouch覆盖，单设Input不足），清左右/跑步并固定TargetMovement；Move/Release清自身姿态。
- 切换远程敌人不释放现有掩体；不再把原GoTo完成/放弃直接当掩体失败（Combat调度会结束低优先GoTo），继续以实际位移/超时和真实路径不可达判断。破坏、近战、同掩体敌人撤离等先前明确条件仍有效。
- cover原生夹具增加中心20单位不算到达、5单位到达、驻守11单位保持、20单位回中心断言。双端编译/现有回归验证；仍需实机验证持续交火站位和动画。

## 2026-11-11 螳螂与植物骷髅伪装研究（只读，未改功能）

- 原版Content/Characters/Mantis/Mantis.xml的latchonto AttachToWalls=true、FreezeWhenLatched=true；IsLatched时MaxPerceptionDistance500并持续mantiscamouflage/ concealed，离开附着恢复感知并播放碎块/声音。Ragdoll有Camouflage 1/2/3额外肢体，通过IsLatched控制Alpha；不是生成另一怪。
- 本机Barotrauma.dll反编译LatchOntoAI到%TEMP%/aic_cover_LatchOntoAI.cs：Idle自动找墙明确要求AttachToWalls && character.Submarine==null && Level.Loaded!=null，只找VoronoiCell关卡岩壁；不是所有隐藏绘制都不支持Hull。AttachToSub属于攻击/攀附结构路径，不是简单打开就获得室内待机拟态。
- Barotraumatic实际植物伏击入口在Characters/PlantSkeleton/PlantskeletonItems.xml:3的plantskeletonitem，不在Plantskeleton角色AI。LevelResource负责关卡岩壁分布，ContainedSprite(usewhenattached)显示fiberplant图；MotionSensor range400（实际X/Y半范围矩形）、Human、minimumvelocity0、间隔.025，检测后Always延迟2秒condition-100，OnBroken以.8概率SpawnCharacter Plantskeleton并strengthen12、碎块声音、移除物品。不是骷髅原地变形。
- 本机MotionSensor/LevelResource已反编译到%TEMP%/aic_cover_{MotionSensor,LevelResource}.cs：人物检测按WorldPosition，无CurrentHull==null限制；墙体/潜艇检测才另有分支。故植物道具自动散布与附着外观依赖LevelResource/Attached，但传感器触发+生成怪物不限定舱外。室内版本可普通固定Item/常规Sprite+原MotionSensor/OnBroken生成；hideinmenus/noninteractable/canbepicked=false等配置需注意。仅源码推断，未实机舱内生成。

## 2026-11-11 掩体减压与缩放装备断肢恢复修复

- TacticalCover新增SuppressionMultiplier，沙包XML显式0.5（向用户说明为可调默认减免50%）；角色中心在有效同潜艇掩体内时取最强减免，不依赖隐匿/蹲伏，不重复叠加多个掩体。ProjectileSuppression在衣物/护甲过滤前乘系数，只影响掠弹。
- ScalingWearable.Rebuild原来Recreate丢失断肢/断关节状态。现在重建前按同布局索引保存关节IsSevered、肢体IsSevered/HiddenByProsthesis及断肢变换速度；Teleport后恢复，再RebindWearables让已安装义体按原版重新连接。直接恢复约束断开状态，不重放截肢/掉手持物事件；MechanicalSevering.RememberRestoredJoint标记恢复关节，防止再生成机械肢体掉落物。穿、脱缩放装备均走此修复。
- 双端全源编译0错误；更新aic_cover_check夹具增加掩体0.5系数和实际ApplyAffliction强度10→5断言后PASS。首次旧断言预期10失败是新减免生效，已调整夹具保持原测试并单独验证减免。尚未完整游戏场景验证穿脱装备的断肢/已装义体、联机表现。

## 2026-11-11 用户修正沙包语义、卡住检测、护甲压制与撤离

- 沙包是角色进入的大阻弹碰撞体，不需要敌我连线方向筛选；核对生产代码没有此筛选。上一轮“候选是否挡在敌我之间”建议错误，勿再加到此类型。
- TacticalCoverAI将接近距离改为潜艇内实际位移10显示单位窗口：持续移动输入但3秒无位移判卡住，8秒无位移兜底，正常绕路刷新。已确认战斗敌人进入同掩体，释放预约、排除该点、验证两侧出口原版路径并跑出范围，然后重选；退出失败交还原AI、不传送。人类检查现有战斗目标列表，EnemyAI检查当前目标，非全知发现隐藏敌人。
- ProjectileSuppression选附近肢体，经Limb.AddDamage与CharacterHealth.ApplyDamage走衣物/护甲减免，仅传压制aff，不调用完整攻击附带效果；无肢体回退原接口。旧文档“不经衣物护甲”已被此修改替代。
- 新逻辑需实机验证绕路、原地跑动、同掩体敌人撤离、实际穿戴压制减免。旧夹具主要覆盖无骨架健康回退和已有碰撞/占位，不能宣称已验证完整穿戴或撤离地图。

## 2026-11-11 掩体实现复查

- 修复到达掩体后的驻留时间仍计入移动超时：现在每次保持掩体刷新行程时间/进展基线，避免站位被推开时立即误判失败。压制的原版直接命中集合改为每次采样统一并入processed，避免对每个候选重复扫描Hits。CLIENT/SERVER全源编译及现有原生掩体夹具通过；驻留后受推的完整地图行为尚未实测。
- 审阅明确：耐久800、范围10米、一掩体一AI、8秒超时/黑名单、2米/1米察觉距离是实现时自行选定的默认值，不是用户明确指定的平衡规则。室内地面人形限制、同潜艇查询、EnemyAI遇XCOM控制器整体让出均为当前实现边界，不能称全部用户需求已实机覆盖。
- 剩余改进：3秒欧氏距离无进展可能误伤绕路，宜使用路径进度；寻路集中预算/错峰；可达且真正提供防护的候选评分；跨潜艇查询。未在这轮擅自扩展平衡规则。

## 2026-11-11 最新实现：沙包掩体、AI与已有aff的0.5米掠弹压制

- 用户授权预设XCOM沙包、Projectile碰撞、内部向外放行、掩体隐匿、远程威胁下AI跑入蹲伏、损坏释放重选、不可达黑名单、无传送。新增Items/Environment/sandbag_cover.xml及filelist注册，采用XCOM使用的原版图集区域，不依赖XCOM包；无Holdable/Fabricate/现场部署。标识aic_sandbag_cover，耐久800。
- 新增TacticalCover.cs、TacticalCoverAI.cs：Projectile-only静态碰撞，Launch/Update/碰撞/DoRayCast与原版PickBody内向外放行，离开后再进入重新阻挡；正常视线查询忽略沙包通用遮挡，角色隐匿由现有Concealment/渐进察觉处理。蹲伏/低姿态、中心和头部在掩体中才隐藏。没有额外直接把人物永久判为不可见的CanSeeTarget钩子。
- 人形HumanAI/EnemyAI地面室内战斗适配：实际已确认敌人当前手持远程武器才进掩体；默认范围1000显示单位、一AI一预约，先PathFinder可达检查、AIObjectiveGoTo/原版转向、跑入蹲伏，保留原版射击。默认超时8秒/3秒无进展，失败排除8秒；近战/损坏/不适用释放。根Character配置aicusecover=false可关。检测XCOM_LeoExpand_harmonyPath已控制EnemyAI时让出EnemyAI，不复制其20秒传送兜底。
- **用户纠正压制实现**：不要新组件、新压力计时器和额外AI蹲伏；已有aic_suppression就是效果。已移除这套误加设计。ProjectileSuppression.cs现在只是静态工具，读取Projectile.Attack.Afflictions中aic_suppression正强度及Attack.DamageMultiplier，对实际弹道0.5米（50显示单位）内角色走原版ApplyAffliction；包括玩家，不仅AI。原aff的散布/衰减/30上限/趴伏照旧。未改原aff数值，未批量加到所有弹药；已有aic_test_suppression_bolt可测。不要重新要求XML的ProjectileSuppression组件！
- CautiousInvestigation.Projectiles.cs复用实体弹0.1秒1～3段实际区间/hitscan真实停止，保留烟雾条件。通用压制仅已写aff弹丸跟踪；NearbyCharacters用World.QueryAABB局部候选池、距离/视线/单弹去重，不逐弹扫CharacterList。直接命中当前已在Projectile.Hits的角色不额外算掠弹，墙体隔离，自身排除。掠弹ApplyAffliction遵循原版健康抗性/免疫/活力归一化，不套服装肢体DamageModifier。
- 修改Concealment.cs与OpticalCamouflage.cs：添加掩体来源fallback及隐匿人物观察入口，不覆盖穿戴迷彩注册；Reveal同时通知穿戴和掩体，避免暴露后来源切换立即隐身。无改迷彩渲染。
- 临时原生探针%TEMP%/aic_cover_probe.py + aic_cover_check.cs，双端全源编译/11挂钩共存（含烟雾、屏障、光学迷彩）及真实Farseer/Attack/ApplyAffliction夹具。覆盖内外射线、实体离开重新拦截、损坏、本地候选、aff触发/强度、0.5/0.51米、LOS、去重/叠加/上限/自身/直接命中、隐匿暴露与复合来源、远近战武器识别、失败释放/黑名单。原烟雾曲线/生命周期双端回归通过。无完整AI地图/渲染/联网实测；必须保留这条边界。
- 说明与实机测试入口：Docs/沙包掩体与掠弹压制.md，两处Docs索引及实施前研究报告已标注。最终CLIENT/SERVER均0错误、11挂钩/原生夹具全部PASS，XML唯一注册/原版图集存在/无额外压制组件/新文档链接检查PASS，测试进程均退出0。当前分支compat/unstable-1.15.24，保留大量既有未提交改动，无提交/推送。全局diff --check有既有装备尾空格及filelist混合CRLF行提示，未批量格式化。下一步为用户实机反馈；不要重复实现或把旧研究“未实施”当作现状。压制空间查询当前限定同潜艇，跨潜艇hitscan整段尚未扩展多空间查询。

## 2026-11-11 最新研究：现有掠弹接压制与XCOM掩体补丁（未实施）

- 用户问烟雾掠弹能否接通用压制/掩体，并指出工坊XCOM Alien Intelligence Patch。核对当前CautiousInvestigation.Projectiles：实体弹0.1秒实际区间1～3段、hitscan真实停止、最近点距离/视线可复用；目前采样和候选均被WatchingSmoke/烟雾射手/烟雾戒备states限制，需提取共享事件、多消费者，不能仅删烟雾判断。保留隐匿公平性与单弹重复采样去重、火力密度限流。
- 找到工坊3797834409，补丁1.4声明1.13.4。离线反编译Windows Server XCOM_LeoExpand.dll到 `%TEMP%/aic_xcom_intelligence_research_20261111`，工具aic_xcom_intelligence_{types,decomp}.py；未加载DLL或做1.15挂钩兼容验证。TLCharacterControlSystem指定13类EnemyAI异形，同潜艇10米找带XCOMcover的WayPoint，随机选未被活角色占用者，MoveTo/Guard/Disabled/Vanilla；默认到达与守位半径100显示单位，移动20秒不到会TeleportTo。主要为地图驻守，不具备通用压力/按弹道选掩体/探头换弹等完整战术系统。
- 对照工坊核心3428506670版本1.77与本地XCOM配置，XCOMcover物品五种静态耐久掩体是另一层，tag不会自动转为路点或百分比护甲。不得把早期已删除XCOMCoverAI.lua文档当成此DLL验证。物理挡弹对RepairTool/宽束等需分别核对，不能自动统一。
- 建议人类AIObjective先接共享掠弹/压力、实际方向防护/射击位、预约/失败回退，再适配EnemyAI；不照搬20秒传送兜底，不和其他EnemyAI控制重复抢移动。尚未设置平衡数值或改生产。报告 `Docs/掠弹压制与XCOM掩体AI接入评估_2026-11-11.md`，两处索引补入口。

## 2026-11-11 最新研究：Intravenous 2 潜行与AI（未移植功能）

- 用户要求看E:/SteamLibrary/steamapps/common/Intravenous 2。已读本地exe附加ZIP，2953条目/1632 Lua脚本，实际为带调试信息的LuaJIT v2字节码。Steam appmanifest2608270 buildid23808068。只读游戏，核心脚本解到 `%TEMP%/aic_intravenous2_research_20261111`，readable子目录为恢复结果；工具 `%TEMP%/aic_intravenous2_ljd` 从Dr-MTN/luajit-decompiler克隆。没有运行恢复代码或游戏，未修改AIC功能。
- 主要确认：按目标detection与独立sight/hear位置及年龄、getBestHunch；亮度/运动/趴卧与视野边缘影响暴露；声音分类、环境噪声掩蔽、四叉树筛选和约10方向遮挡近似、噪声反应队列；观察者环境记忆需视角/射线确认，损坏摄像头/血迹/延迟缺席巡逻线索；尸体调查任务阶段；无线电设备/接收者/消息年龄与增援流程；近弹/落点fear、不同经验配置、掩体占用/危险/探头/换弹返回；继承状态机+任务；网格A*、排队取消与只读网格消息的线程寻路。
- 避免过度称赞“绝无透视”：恢复的investigate_body:update尸体诱饵分支读取实际game.playerActor位置，其他声音分支也持有发射者信息；报告明确不把这些当作公平证据推理照搬。反编译有参数/局部变量等瑕疵，不照抄逐字代码，不声称所有脚本都无行为树。不将俯视线程/声学射线直接搬到Barotrauma/Farseer主世界。
- 对照AIC LastSeenSearch/CautiousInvestigation等，建议先统一线索快照与年龄，再环境记忆和通信，最后压力/掩体；已有察觉/尸体/烟雾压制不重做。未证明其有AIC设想的制服ID通信认证。详细报告 `Docs/Intravenous2_潜行与AI机制借鉴_2026-11-11.md`，两处Docs索引已补入口。此次仅研究/文档，无提交推送。

## 2026-11-11 最新：Docs过时说明整理（仅文档）

- 用户要求整理更新过时md。初始扫描兄弟 `../Docs` 80份与主模组 `Docs` 8份，共88份；新增两处README统一入口及 `../Docs/文档维护记录_2026-11-11.md`，现91份。完整清单标明当前说明、研究、设计、历史记录和分享快照；没有按时间戳盲删资料。
- 重点更新工程结构/旧singularity名称和版本、Lua与C#加载边界、旧计划范围、钩锁交接/早期设计/运动新修订、焚风描边、棱镜1.5秒普通reload及过充入口、站点隐匿犯罪与曲线烟雾检测、义肢职业提取状态、物竞天择组件参考、太空/独立包边界。热量旧资料包已明确不应重装已删除HeatBuildup.lua。DPS/TTK/阶段验收保留为旧快照，未重算CSV。
- 唯一现存源码映射修正运动/背包/CloudProjectileFilter旧平铺路径；3个缺失旧来源改为历史代码路径文字（XCOMCoverAI、SET OutspaceLowGravity、VCEProbabilityFields），会话提取的历史绝对路径保留并加归档说明。ZIP、分享源码、资源及功能代码未改动，保留其他未提交修改。
- 文档本地链接检查（除已注明的会话归档旧路径）、完整88份清单、UTF-8与关键源码路径已核对；详细验证输出见本轮工具记录。仅文档改动，无需重跑C#或游戏测试，无提交推送。

## 2026-11-11 最新研究：扩展高周波/酸蚀等多来源减甲的性能（未修改功能）

- 用户问未施加的新aff性能、扩展来源和每护甲系数的开销。核对 AICArmorPenetration：ReadOffsets每Limb.AddDamage一次快照，热量+两级碎甲分别调用原版线性GetAfflictionStrengthByIdentifier，空来源也遍历当前aff；不是每护甲层再读。仅加XML定义不自动给角色创建/更新aff。
- `%TEMP%/aic_affliction_cost_probe.py` CLIENT Release夹具，原版查询，i5-12500H；未命中减甲标识，现有实例A=0/10/30/100，3次→5次查询中位微秒分别 .0925→.2728 / .7713→.9734 / 2.1375→3.7702 / 4.8737→9.5892。循环每轮托管分配0。每组预热10万，5×20万轮。仅查询微测、非场景/FPS测试，不能将局部查询倍数说成整帧倍数。
- 建议来源ID仍分开，但读取合成一趟现有aff扫描（O(SA)→O(A)），护甲系数加载时缓存、有效来源乘加、不每来源新增全局逐帧轮询。未实现高周波/酸蚀或它们的护甲来源系数。报告 `../Docs/AIC_多来源碎甲状态性能核对_2026-11-11.md`。保留全部未提交生产修改。

## 2026-11-11 最新调整：物竞天择改用归一化前强度，转化0.8

- 用户指出高最大活力会稀释原版存储aff强度，要求改成最大活力归一化前的数值，比例0.5→0.8。已修改 `AdaptiveResistance.cs`：BeforeAdd保存 `MaxVitality / 100`，AfterAdd将实际存储增量乘此值还原，再乘conversion/100增加抗性。保留护甲/已有抗性减免与实际aff上限；不计算肢体传导。组件默认值与物竞天择XML均改0.8，上限0.5、每秒衰减0.01不变。
- 两语言天赋描述及 `../Docs/AIC_物竞天择与适应性抗性组件.md` 已按最终行为更新。以下原始实现节中的“最终新增aff×0.5”已被本节取代，勿回退。
- 双端 `%TEMP%/aic_adaptive_probe.py` 全源编译0错、5处真实钩子及原版伤害/健康方法夹具通过。新增最大活力50/100/200/400对照：相同输入20，各储存40/20/10/5 aff，均得到16%抗性；第二击剩16.8强度，各累计29.44%。另验证MaxVitality200、原枪伤195→封顶200，仅按实际新增5aff还原10强度，获得8%抗性。上限、衰减、具体标识隔离、同次伤害延迟生效等原验证继续通过。XML数值与diff --check通过，未实机战斗或联网复测。

## 2026-11-11 最新：物竞天择与可复用适应性抗性组件（已实现）

- 用户明确：按具体状态标识，按最终新增的肢体 aff 强度，不算传导；转化50%，每种上限50%，每秒衰减1个百分点。已实现 `CSharp/Shared/Equipment/Armor/AdaptiveResistance.cs`，并在 CombatTalents.xml 注册 `aic_natural_selection`（物竞天择）、两语言描述，复制指定 E:/ZEPHON.../HeartlessArtificerAffinityUpgrade_icon.png 为 `UI/Talents/natural_selection.png`（原样320×320）。未擅自分配职业树，测试命令 `givetalent aic_natural_selection`。
- Talent 配置子节点 `<AdaptiveResistance conversion="0.5" maxresistance="0.5" decaypersecond="0.01" afflictiontypes="damage,burn" />`，按实际 CharacterTalents 读取并缓存配置；同节点可作为穿戴 Item 的组件（需要实际穿在角色非手持装备槽中；不自动支持嵌套枪械配件槽）。默认仅直接扣活力的 damage/burn 非buff，包括枪伤/酸蚀/相同类型模组伤害；排除流血/失血/中毒/眩晕/EMP。
- 底层 AddLimbAffliction 完整重载前后按健康组+Prefab读取真实存储增量（缓存FieldInfo只读健康分组，避免直接访问私有类型运行时失败）；GetResistance multiplicative组合，ApplyDamage/ApplyAffliction嵌套批次 finalizer后才增加抗性。Timing.TotalTimeUnpaused惰性衰减；CWT弱角色数据，不逐帧扫描。相同来源不叠加，择较高上限再较高转化的完整配置。EndRound/Dispose清空临时抗性，不跨局保存。
- `%TEMP%/aic_adaptive_probe.py` CLIENT/SERVER全源编译0错，实际安装5处Harmony钩子；原版 AfflictionPrefab/TalentPrefab/CharacterTalent +真实 AddLimbAffliction/GetResistance/ApplyDamage/ApplyAffliction 的无场景健康夹具验证通过：增量20→10%，已有抗性后的实际增量、ID独立、上限/饱和/非叠加低覆盖、排除非伤害状态、未暂停衰减/0下限、嵌套批次/真实批次、乘算、MaxVitality200→10aff→5%、无天赋不变、失去能力和换局清理。图标尺寸/源字节、XML唯一标识与语言检查通过；初次临时夹具私有LimbHealth构造报MethodAccessException后改反射，生产也避免直接私有字典访问。
- 权威端计算、原版健康数据正常同步；未新增抗性网络包或HUD，联网客户端本地不持有临时抗性字典。未实机渲染/完整战斗/联机测试。说明 `../Docs/AIC_物竞天择与适应性抗性组件.md`。保留其他未提交修改，无提交推送。

## 2026-11-10 最新：义体测试职业提取为独立技术分享包

- 用户要求独立技术分享并从主模组移除。分享目录 `../Docs/义肢预装测试职业_分享包`；安装其中 `ProstheticBirthTest` 文件夹到 LocalMods。README、技术说明、测试步骤均齐全，不携带游戏 DLL，不依赖 AIC。
- 主模组已移除 `CSharp/Shared/Movement/ProstheticTestJob.cs`、`Jobs/prosthetic_test.xml`、`Talents/prosthetic_test_tree.xml`，以及 filelist 两项注册、两语言各两项职业文本；维勒斯义肢/其他未提交修改保留。历史交接中的测试职业路径不再代表主模组现状。
- 独立包保留职业 ID `aic_prosthetic_test`、四件原版义肢与出生安装逻辑，namespace 改为 `AIC.TechnicalShare.Prosthetics`，Harmony ID 为 `aic.share.prosthetic.birth.test.job`，提供独立 ModConfig 双端入口。
- `%TEMP%/aic_share_prosthetic_probe.py` CLIENT/SERVER：独立源码编译 0 错、原版 GiveJobItems postfix 安装成功、职业/空天赋原版解析、四槽原版配置兼容与无关角色过滤通过。XML/注册/语言/职业图标与 12 项原版义肢贴图路径检查通过；未实机生成角色或验证存档/网络/渲染。
- 目标压缩包 `../Docs/义肢预装测试职业_技术分享包_2026-11-10.zip`，包含可加载目录与三份说明。旧测试职业存档需要继续启用独立包。勿与仍内置此职业的旧 AIC 同时启用。
- 收尾已完成：压缩包 10 个文件与源目录逐字节一致、无 DLL/越界路径；主模组功能目录无测试职业残留引用；移除后主模组 CLIENT/SERVER 全源编译均 0 错，diff --check 通过。未提交或推送。

## 2026-11-10 最新研究：伤害传导与XCOM电浆高伤害（无功能改动）

- 用户问原版伤害传导/damage机制，举XCOM电浆灼烧比枪伤疼。研究报告 `../Docs/AIC_伤害传导与XCOM电浆灼烧核对_2026-11-10.md` 已保存。
- 工坊3428506670 XCOM Terror From The Abyss 1.76/Afflictions.xml:82，XCOMplasmaburn type=damage、limbspecific、maxstrength200，Effect multiplybymaxvitality=true maxvitalitydecrease3.25；原版gunshotwound相同但终值2，所以裸身同强度/部位电浆为1.625倍。还有对后续XCOMplasmaburn/burn -0.01抗性；附加burn5只限非人类、非XCOMalien且Health>=90，不能说普通人因此每秒burn5。
- 健康链：伤害先经Limb.AddDamage防护→ApplyDamage/AddLimbAffliction储存强度×100/MaxVitality×(1-Resistance)→Effect曲线→部位活力倍率→汇总全身活力。Effect vitalitydecrease是当前活力负担，不是DPS。普通人type=damage头2、手脚健康组.5、躯干1，普通burn不匹配这些damage倍率。裸身100HP输入20：枪伤头40/躯干20/手脚10，电浆65/32.5/16.25；burn各部位20。
- AIC GDF护甲第一件哨兵gunshotwound .28、burn .45均不匹配电浆identifier/type，实际无电浆DamageModifier。仅此层躯干输入20时枪伤5.6、电浆32.5，约5.804倍。不是穿甲抗性没挂钩，而是未选中防护。不能自动给所有护甲加通用damage防护，未获得此修改指令。
- 原版StatusEffect通常仍DamageLimb过护甲；直接CharacterHealth.ApplyAffliction脚本可跳过Limb防护但仍健康抗性。爆炸/多肢体效果看DivideByLimbCount；XCOMalienfire1同一Attack四条电浆20@.9、10@.75、5@.25、5@.1可叠加。AttackResult.Damage是GetVitalityDecrease(null)估计，不是最终实际HP差。旧Attack XML damage/bluntdamage等属性原版报要求改Affliction，C# Attack(floatdamage...)则创建InternalDamage等状态，二者需区分。
- 临时 `%TEMP%/aic_damagepath_probe.py` 与 `aic_damagepath_check.cs` 双端全源编译+原生数值函数验证通过：20/40/60枪伤对应32.5/65/97.5电浆，MaxVitality50/100/200归一化后同新命中负担，GDF原生匹配边界，AttackResult32.5。探针去图标/StatusEffect只测真实XML属性与Effect曲线，不是实机。初次未LoadEffects得0，补齐原生加载步骤后通过。反编译 `aic_damagepath_{Affliction,AfflictionPrefab,Attack,AttackResult,StatusEffect}.cs`；CharacterHealth已有startprosthetic文件。
- 无生产代码/数值/工坊文件修改。用户中途“继续”继续本研究。

## 2026-11-10 最新研究：义肢装甲叠加与现有穿甲抗性复核（无功能改动）

- 用户连续问义肢是否Wearable、可否DamageModifier/与衣服潜水服叠加，以及AIC穿甲抗性是否起效。已核本机1.15.28 Limb.AddDamage、Wearable、AICArmorPenetration。义肢是Wearable，条目加组件内，命中同肢体匹配伤害/扇区后逐层乘算；图像隐藏不移除WearingItems，因此不等于护甲失效。左右Wearable需各自配置。原版多sprite同一肢体可能重复收集同组件防护，设计时需注意。
- AICArmorPenetration位置 `CSharp/Shared/Equipment/Armor/AICArmorPenetration.cs`，XML字段 penetrationmultiplier/penetrationoffset 在DeflectProjectiles=true且DamageMultiplier<1时进入逐层插值，义肢/内衣/外衣均支持。各层独立用原输入穿甲，不传递消减后的穿甲给下一层。测试职业现用未改原版基础义肢，没有自动新增防护/穿甲自定义值。
- `%TEMP%/aic_armor_resistance_probe.py` 与 `aic_armor_resistance_check.cs` 双端全源编译0错误、5个真实Harmony挂钩安装通过（含Limb.AddDamage transpiler），原生DamageModifier读写、构造属性登记、m=.2 p=.6 resist=.5 offset=-.1 => .36而非.68、限幅、热量/破甲偏移、多层独立乘算通过。是假Affliction+生产插值数值测试，不是完整受弹场景。最初假对象漏填Affliction缓存Identifier导致破甲项没算、字段名猜错，已修探针，生产代码未改。
- `../Docs/AIC护甲穿甲修正_原版机制与方案.md` 已更新真实代码路径并新增本次复核结论。查阅了官方Wearable/Limb公开源作为补充，本机反编译为当前版本依据。没有修改装备数值。

## 2026-11-10 最新：原版四肢义体测试职业（已实施，待实机测试）

- 用户明确要求新增测试职业，出生预装原版手脚义肢、天赋留空。
- 新增 `Jobs/prosthetic_test.xml`，职业ID `aic_prosthetic_test`，中文“义体测试员”，allowalways=true、initialcount=0、助手图标/衣服/基础技能+ID/耳机。原版 `prostheticbasicarm` amount2、`prostheticbasicleg` amount2 普通库存生成（equip=false），由下面的初始化器就地安装，未创建四件额外副本。
- 新增 `Talents/prosthetic_test_tree.xml`，空 TalentTree，不给天赋。filelist 新增Jobs/TalentTrees；中英文本新增JobName/JobDescription。
- 新增 `CSharp/Shared/Movement/ProstheticTestJob.cs`：Character.GiveJobItems postfix，仅权威端且 Info.ActualJob 为测试职业、每Character一次。取初始库存原物品，根据LimbType的远端连通集合找上游关节，检查父级仍连接MainLimb与槽资格，原版SeverLimbJoint(...disableSeverEffects:true,dropProstheses:false)，再普通TryPutItem指定四个义肢槽。检查Native ProstheticForLimbs建立，保留原版精灵绑定与库存网络事件。还原父级LinearVelocity/AngularVelocity避免原版无特效截肢仍施加的冲量，HealthUpdateInterval=0。无每帧补装，手动拆下不会自动长回；回合清理CWT。
- 双端全源编译0错误；`%TEMP%/aic_prosthetic_job_probe.py CLIENT Barotrauma.dll` / `SERVER DedicatedServer.dll` 真实GiveJobItems Harmony安装与Native JobPrefab/空TalentTree解析通过；数量、四槽匹配、人体可截关节、职业可选、无关角色跳过检查通过。原生TalentTree为internal，首次探针直接new触发MethodAccessException，已改反射构造；生产代码无该问题。无GPU环境probe去掉Jobicon节点后解析，图标文件与原版义肢纹理单独验证，XML和唯一注册检查通过。
- **未实际生成完整角色/查看贴图/测试步态或联机存读档**，需用户重启选择“义体测试员”进行验证。报告 `../Docs/AIC_1.15_开局预装义肢与贴图排查_2026-11-10.md` 已加实现状态与测试步骤。
- 所有已有未提交修改保留；未提交/推送，原版Content未改，无新贴图。

## 2026-11-10 最新研究：出生预装义肢（没有功能修改）

- 用户问unstable开局义肢与缺贴图，附群聊反编译截图。新增完整报告 `../Docs/AIC_1.15_开局预装义肢与贴图排查_2026-11-10.md`。本机CLIENT/SERVER文件版本1.15.28.0；这次函数体检查为CLIENT反编译，未实机复现、未实现出生安装器。
- **截图关键遗漏：HumanPrefab.InitializeItem 是 NPC 物品路径，两条TryPutItem都allowReplacingIntactLimb=true；玩家职业 Job.InitializeJobItem 并非此路径，未传覆盖参数！** 完整肢体仍拒绝职业义肢预装。Job多Pickable还只取首个Wearable槽，双侧义肢不能简单假定amount=2就左右装好。
- user=null→item.Equip(character,true)禁一次安装效果成立，但Wearable.Equip的sprite.Init/Picker/sprite.Equip/OnWearablesChanged在该分支之外，基本贴图不是靠OnEquippedAsProsthetic事件生成。AIC维勒斯此事件只有安装声，贴图直配Sprite；生物免疫由VelesProsthetic运行与槽位判定，不需要重播安装事件。
- TryEquipProsthetic隐藏原模拟肢体并重接物理，Unequip重新断开是替代义肢的语义，不能一概称Bug。CharacterHealth.Save明确将HiddenByProsthesis端点关节记为severedjoints，Load先恢复断肢。AIC克隆Persistence已有先Health.Load再SpawnInventoryItems的正确顺序，可借鉴。
- 建议后续针对出生配置，在权威端骨架/库存/装备就绪后，校验父级→无断肢特效准备对应缺肢→正常义肢槽安装→幂等初始化必要组件/同步。不全局放开完整肢体、不手写一个IsSevered、不每帧Unequip/Equip、不全局补发安装事件。外骨骼保持肉身应走普通穿戴覆盖。
- 官方#17816是旧1.15.14多模式容器初始化问题，2026-09-21已标记处理；本机ItemContainer编辑器提前返回、SwappableProsthetic空表后容器有内容可重新FindLinkedItems。#17890旧1.15.17缺父级飘义肢，本机已有主肢体连接检查失败Drop。不要拿旧版报告直接断言当前仍有同一Bug。SwappableProsthetic真实namespace为Barotrauma（不是Items.Components）；首次反编译错namespace已纠正。
- 临时反编译 `aic_startprosthetic_{Wearable,CharacterInventory,HumanPrefab,Job,CharacterHealth,WearableSprite,SwappableProsthetic}.cs`。结论与建议已入新报告；其他代码与未提交修改未动。

## 2026-11-10 最新：烟雾实体弹低频近似轨迹检测（已实施）

- 用户要求把烟雾射出实体弹掠过 AI 的逐帧检测优化为类似法槌的粗略曲线，少量段数即可。法槌 `GavelTrajectory.cs` 是客户端每0.1s预测2.4s/48段且逐段查墙；本改动没有复用未来预测，避免弹丸未到就触发反应。
- 修改 `CautiousInvestigation.Projectiles.cs` 与 `CautiousInvestigation.cs`。Flight每0.1s才扫描观察者；每帧保留便宜的生命周期/到期检查。以实际位置和两端速度重建已飞过的0.1s，Hermite切线有限幅：偏弯<=8显示单位用1段，<=32用2段，否则3段。跨潜艇坐标系或间隔>0.25s退回实际端点连线。栈上4点，不新增绘图。
- NoticePath 一次遍历候选AI，先求所有粗段的最近点，通过250距离与已知烟雾关联后，只做一次最近点视线检查。100距离内仍允许背后近掠听觉线索；压制仍朝已目击烟雾快照，不因此识破人物。
- HandleProjectileCollision 新prefix保存原版队列传入的碰撞速度（模拟单位转显示单位），postfix仅在原版执行且接受碰撞时立即补查，随后以原版处理后的实际位置/速度重设采样锚点，防反弹跨段/重复处理。停用/粘附强制补查，不等0.1s。新增Projectile→Flight字典，碰撞查询不再遍历全部flight；结束/回合清理同时清两个容器。
- Hitscan仍每发一次原版射线检查，没有新建落点/爆炸感知系统，也未改法槌HUD、弹丸物理或烟雾压制数值。
- 测试 `%TEMP%/aic_smoke_curve_full_probe.py CLIENT Barotrauma.dll`、`SERVER DedicatedServer.dll` 全源编译和真实 Launch/DoHitscan/HandleProjectileCollision Harmony挂钩通过。`aic_smoke_curve_check.cs` 几何测试：高速跨采样掠过、只到实际终点、1/2/3段、跨潜艇与长帧退化，普通重力最大误差1.191、急弯限幅示例7.067显示单位。初版探针期待急弯<6，因生产切线限幅实际7.067而失败，按近似允许范围改为<10后通过，未为了测试扩大生产分段。
- `aic_smoke_curve_lifecycle.cs` 测试真实生产Observe/Impact辅助方法：未到期跳过、到期锚点、碰撞队列速度、无效fixture不截断、短间隔命中立即补查、反弹后锚点、停用与回合清理通过。探针无AI观察者/物理地图，不能当作游戏复测。没有帧率或CPU基准，预计普通未碰撞实体弹AI扫描从逐帧降低到约10Hz，不能宣称整套AI或游戏快6倍。
- 所有其他未提交修改保留，无提交/推送。下一步实际测试从烟雾射出直飞弹、法槌榴弹、反弹/水中弹的附近守卫反应和大量射弹场景性能。

## 2026-11-10 追加：站点光学迷彩绕过修正

- 用户实测蒙面/伪装已正常，但闪避斗篷仍跳过察觉。保留身份与声望逻辑，只调整站点识破入口。
- 查明 StationCrime.Combat 原先 Find(target)==null 先放行；OpticalCamouflageAI.Known 又将站点已有战斗目标当识破依据；ObserveTarget 非隐身时会留下 KnownUntil+8s；AwarenessMeter.Track 直接过滤友好站点NPC，令察觉过程不可见。
- OpticalCamouflage.cs：站点 Known 不再依赖战斗目标本身；站点正常监测迷彩玩家（无需先立案），中立路人看到未启动斗篷不预置8秒识破。新增 AddCombatObjective 前置门槛（Priority.Last）和 AIObjectiveCombat.Act 门槛，覆盖无案件、延迟/直接创建的未识破战斗目标。实际非隐身战斗目击仍记忆8秒，真识破后保持追踪，避免成为战斗中立刻洗掉目标的隐身术。
- StationCrime.Events.cs：识破检查移到无案件return之前；CheckStolenItems.Act 对无案件光学隐藏目标也做识破检查。AwarenessMeter.cs 允许站点NPC对玩家的察觉条，不改变普通队友规则。
- 新临时测试 `%TEMP%/aic_station_camouflage_check.cs`、`aic_station_camouflage_probe.py`：CLIENT/SERVER均0编译错误，实际Harmony安装 OpticalAI CLIENT12/SERVER9。原案件/ID/声望测试仍通过；新增无案件隐身拒绝、90%进度拒绝、真实Known允许、Forget后拒绝测试通过。该新增测试模拟站点分类，未搭建真实地图视线场景；不能称实机验证。
- 尚需用户重启后实测：无犯罪/首次偷窃/拖尸时站点察觉条可见并渐增；旧任务不能直接锁未识破迷彩；战斗中当面隐身仍保持既有追踪。未改蒙面卡、声望结算、装备XML或识破速度数值。

## 2026-11-10 最新：站点察觉、匿名案件、ID 伪装第一阶段（已写入，待实机回归）

- 当前用户任务：站点安保跳过隐匿察觉、失去视线仍追踪；匿名蒙面犯罪暂缓声望，身份检查/敌方拘捕/目击露面后结算；逃脱且换掉犯罪装备撤销未确认归责；站点原版 ID 蒙面偷窃/拖尸先调查；光学隐身犯罪增加察觉；两张原版图标 ID。明确不做制服派系判定/声望嫁祸。
- 新增 `CSharp/Shared/AI/StationCrime.cs`、`StationCrime.Events.cs`、`AnonymousIdentity.cs`、`Items/Equipment/anonymous_id.xml`；改 `LastSeenSearch.cs`、`OpticalCamouflage.cs`、`OpticalCamouflage.Sound.cs`、两语言文本、filelist。设计文档 `../Docs/AIC_索敌隐匿伪装与通缉系统设计.md` 顶部新增实施范围/参数/实机清单。
- 匿名入口是 HideFace + Card 槽 aic_anonymous_id/aic_hacked_id；原版站点卡要求 FriendlyNPC、OwnerName有效、未损坏、专属潜艇 ID 不冲突，原版 AllowDisguises 关闭时不提供这些身份伪装。卡不更改 TeamID/真实姓名/赃物标记。
- StationCrime 用异常安全的事件作用域接 ItemTaken、CheckForDraggedCorpses、RespondToAttack（必须早于 native IsCriminal 与 AddCombatObjective）、OutpostNPCAttacked、StructureDamaged、PlantUprooted、CheckStolenItems.Act。Reputation.AddReputation 只暂存该案件的负值，沿用倍率/轮上限，确认后仅结算一次。正声望及无关事件不拦截。
- 原版 ItemTaken 摄像头直接调用 ISpatialEntity.IsCharacterVisible，绕过 Character.CanSeeTarget；当前仅在 ItemTaken 用 transpiler 替换这一处调用，校验数量恰为1。**不能直接 Harmony patch interface static IsCharacterVisible**，MonoMod SourceClone assertion 会导致安装失败，已移除该失败方案。
- 光学隐身偷窃/开始拖尸每次+0.35原始线索，600距离、同潜艇、RawVisible朝向/遮挡；拖动速度平方>0.04时每0.2s+0.12；容量2下分别17.5%/6%。取放同物品有0.25s回调合并。先 Discover 累积正常线索再加犯罪线索，不重置时间吃掉正常察觉。未识破广播只调查受害人/已报告犯罪点，不能把 visible hull 当作识破角色。
- LastSeenSearch 增加站点 Arrest 模式及友好站点追捕资格；最后目击点搜索8s，Arrest不盲射。StationCrime 10s无目击且无剩余追捕搜索后 Escaped。未确认且头部、主体衣物都换了 prefab 类型才 Closed（外衣优先，无外衣时内衣）；同型号换件/只换卡/背包不算。确认案件不换装清除。只恢复该案件之前没有的 IsCriminal/IsActingOffensively 标记。
- 身份确认：native完整5s搜身检查结束、站点守卫 OnArrestTargetReached 的实际近身拘捕/检查、非光学隐藏且目击露面。不是玩家/同伴手铐事件。不会对已被铐住/失能者每帧追加调查/逮捕任务。
- 持久化：CharacterInfo.Save/ContentXElement构造保存独立 GUID（aiccrimeidentity），不依赖会话EntityID/姓名/换职业外貌；CampaignMetadata `aic.stationcrimes.v1` 保存病例、债项和证物 Charged。每件证物加唯一 `aic_crime_evidence_...` tag 去重，原版所有权/Illegitimate/AllowStealing 保持。债项保存原轮和声望floor，EndRound按原轮上限收束未结算债并滚动轮ID。
- 两卡：aic_anonymous_id 普通ID门禁，aic_hacked_id 支持 Picked/Equipped 的 idcard/id_card/id_... + cap/sec/med/wreck_id/widcard/wcap/wsec/wmed（40K core 2610181908/Items/idcard.xml 的 insignia 参考）。破解绕过ID队伍/专属潜艇限制，不满足非ID钥匙/Contained弹药，不直接操纵门信号。不记名卡默认 OwnerName???；拦 IdCard.Initialize 防止出生身份自动写进卡。使用原版Content图，破解卡蓝色染色。无商店/配方，编辑器或控制台生成测试。
- 检查：双端全源编译0错误；真实插件Initialize挂钩 AnonymousIdentity 4、StationCrime 16、LastSeenSearch 7、OpticalAI CLIENT10/SERVER7。临时 `aic_station_crime_state_probe.py CLIENT Barotrauma.dll` 与 `SERVER DedicatedServer.dll` 均通过：实际Reputation.AddReputation被截获不立即扣、负值上限与倍率、重复确认、关闭案件不结算、GUID、原生CampaignMetadata Save/Load嵌套XML、证物Charged、跨轮、真实RelatedItem.MatchesItem的普通/破解/专用钥匙/排除/损坏/Contained边界。
- 测试辅助 `%TEMP%/aic_station_crime_check.cs` 注入同partial只在临时程序集；Pythonnet没有EntryAssembly，探针用临时Harmony补 Assembly.GetEntryAssembly 避免原版GameMain静态构造空引用，**未修改生产GameMain**。早期uninitialized ItemPrefab假对象少tags字段的探针错误已补齐。首次interface hook失败已通过caller transpiler修复。XML/原版图路径/两语言节点唯一性/filelist唯一注册通过。全仓diff-check有既有CRLF/护甲尾空格，不能全仓格式化。
- **未实际启动游戏、未进行站点场景或联机/完整战役存读档回归**；不要对用户声称实机全部修好。重点下一步按设计文档清单测试站点ID调查、未识破光学犯罪、丢视线搜索、两件外观切换与确定身份不撤销、受击通报、摄像头、重复搜身、存档重连。
- 分支仍 compat/unstable-1.15.24，工作区大量既有改动均保留，Sounds/Jetpack三个已删除文件未碰；无提交/推送/新线程。用户中途“继续”表示继续此任务，不是换任务。

## 2026-11-10 最新：Blacklight 站点偷窃/声望补查（无功能改动）

- 用户问身份伪装对站点/偷窃声望有效否。已补充Blacklight概览文档“站点身份、偷窃与声望”章节。identity appearance只Info.Name/Head外貌+装备/body，不改TeamID/真实Job/IsCriminal/阵营声望，不清已有AI追捕，不能称完整社会身份冒用。
- 真正影响站点是独立blacklight_influence.lua感染链接：I.Bind人类NPC；I.Protected(npc,target)保护宿主及其同TeamID。补丁IsFriendly/AddCombatObjective/AIObjectiveCombat.Act放弃相应敌对；ItemTaken、RespondToAttack范围内CanSeeTarget对受保护offender=false，使被感染NPC忽略目击。未感染NPC不受影响。
- 核对本机原版HumanAIController.ItemTaken（临时aic_latest_HumanAIController.cs）：目击者/摄像头使someoneNoticed=true才ApplyStealingReputationLoss；摄像头直接ISpatialEntity.IsCharacterVisible，不走感染CanSeeTarget补丁；因此感染可间接避免部分目击和声望扣除，不能保证全站/摄像头免罪、不能补回已扣声望。
- 重要CleanRestored范围：blacklight_compat.Filter设置allowstealing=true、originaloutpost空；CleanRestored遍历整个Inventory.AllItems递归，不只恢复装备。身份切换clearInventory(...preserveShared=true)保留Any快捷栏，共享栏/其容器物品也可能一起“洗白”。但属物品标记清理，不是角色洗犯罪。
- 发现版本疑点未验证：兼容脚本写OriginalOutpost/SpawnedInCurrentOutpost；新反编译本机Item源码未发现这些成员（当前OriginalLocationSeed/SpawnedInNonPlayerOutpostOrSubmarine），LuaCs插件DLL文本亦未查到OriginalOutpost。可能当前绑定执行此段报错/变形回滚，但不能未实测就断言。未修工坊。临时反编译aic_blacklight_identity_Item.cs和IdCard.cs。下一步若用户要适配再验证运行成员绑定。

## 2026-11-10 最新：工坊 Blacklight 内容概览（只读研究）

- 用户问下载的虐杀原型Blacklight有什么。定位 D:/steam/steamapps/workshop/content/602960/3833318567，filelist名Blacklight — Carrier，版本0.28.36，gameversion1.13.5.0。README/部分中文仍0.28.23旧文本，不能照抄当当前行为。新增 Docs/Blacklight_Carrier_本地内容与实现概览_2026-11-10.md；未改工坊或生产功能，未启动游戏/做兼容测试。
- 主要LuaCs职业bl_carrier，另隐藏bl_spawn_worker；XML82个Talent定义、当前树79选项，四分支common/hunter/progeny/morphogenesis。功能：生物质吞噬/回复、双爪/利刃/锤/生物盾、防御/机动壳、3身份伪装+装备身体归档、技能增长/永久天赋、感染链接盟友、基因样本+临时人/怪衍体、结茧共生潜艇远控设备/门/炮塔与陷阱、活体补丁、水压氧气适应、死亡残余投喂60生物质重构茧等。源码/报告列出对应文件。
- 原生MeleeWeapon+Wearable实体突变，Lua生成装备和附加Attack；不是频发短命射弹。利爪reload.95 range120，刀1.5/180 穿透.35/.60，锤1.7/130。隐藏dash模板不等于开放冲刺功能。
- 生物盾blacklight_shield.lua拦AddLimbAffliction消耗hp，基础240/天赋380，举盾条件、破碎/等待/再生；不是实体盾碰撞挡弹。伪装blacklight_memory保存CharacterInfoXML、装备与body；compat管理augmentation/amputation/genetic状态，HealthInterface等处理，不能称已兼容AIC义肢。
- 重要：blacklight_trophies.lua候选来自目标UnlockedTalents加其职业天赋表，不仅是死者已学；过滤bl_与已拥有，最多随机3候选选1永久GiveTalent/持久化。身份切换不等于完整转职业继承所有天赋。
- 视觉blacklight_vision.lua范围7500单位、.5秒候选更新、最多24屏幕附近角色/每人最多3大肢体UIThermalGlow，不查墙体视线，一般/画皮/尸体色不同；不是整人轮廓蒙版。blacklight_render共享回调按需开关挂钩、450/160线段预算、自适应降档，没有实测性能数据。
- 后续如用户指定研究某项，再沿文档源码入口深入；不要自动把整套系统接入AIC或宣称当前1.15已兼容。

## 2026-11-10 最新：本地链锯实现核查（只读，无功能改动）

- 用户问诸海链锯重剑和其他mod电锯是否发射短命射弹。已读本地诸海 Content/Weapons/weapons.xml:2298-2461，filelist明确加载此文件；不是Fallback/weapons1.xml。未发现sawsword_large/sawblade专用C#/Lua引用。
- 诸海sawsword_large确实RangedWeapon reload=.04 holdtrigger=true，标称25发/秒，OnUse补SpawnItem sawblade到隐藏弹仓，另有SpawnWithId初始刀刃。sawblade贴图仅1x1、Body140x40、gravity0、低launchimpulse、Projectile removeonhit=true、原版maxtargetstohit=3、Attack裂伤2.5/流血1/穿透.15等；OnNotContained delay=.02 Remove。因此是宽碰撞盒短命隐藏射弹模拟连续锯齿，不是原剑身Melee碰撞。
- 同一重剑还叠RepairTool：range160、structurefixamount=-.8、firedamage50、修焊接门/损伤物品/命中特效，StatusEffects给RangedWeapon倍率/penetration增减。不能简化成仅射弹或断言所有伤害只来自射弹；holdable管姿态/声音/属性变化。不要把maxtargetstohit3改述成角色去重的三个单位。
- 对比：Arakneas' Mod/melee.xml:601 arak_chainsaw用RepairTool range100、OnSuccess Limb裂伤70/流血60、消耗焊料，无链锯射弹；Barotraumatic/Items/Tools/clownitems.xml:3 Sawcrazychainsaw、:148 trimmer用RepairTool range45，OnUse Limb伤害、电池、材质音效/切结构，无射弹；ACAWeaponsExpand/SpaceMarineWeapons.xml约213链锯剑用MeleeWeapon reload.75；ACAWeaponsExpand/chainsaw/chainsaw.xml:31 chainsawdeathbringer用MeleeWeapon reload1、Attack和OnUse/OnSuccess额外伤害、内部chainsawdeathbringer.draw物品记录蓄锯状态，不是弹药射弹。相关ACA/Arak文件均在各自filelist加载。
- 本轮仅XML/脚本静态研究，没有启动其他mod游戏或性能测试，没有修改装备。若后续设计AIC链锯，RepairTool适合连续射线接触切割；短命宽射弹适合有体积的伤害区但增加实体生成/物理/网络成本；不能报未经测试的DPS/FPS。

## 2026-11-10 最新：AIC 光学迷彩受击故障特效（已实施，待游戏复测）

- 用户要求将上轮 Time of Sins 研究要点加入迷彩。新增 CSharp/Shared/Equipment/Armor/CamouflageHitGlitch.cs、CharacterSpriteParts.cs；修改 OpticalCamouflage.cs、FoehnThermalOutline.cs、Items/Equipment/evasion_cloak.xml 与分析文档。没有依赖/修改工坊 ToS。修改前两份 C# 备份 `%TEMP%/aic_camouflage_glitch_20261110_001255`。保留全部既有未提交修改，无提交/推送。
- OpticalCamouflage.HitGlitch 默认 true，斗篷 XML 显式启用并更新说明。ApplyAttack 新增 BeforeDamage prefix 捕获命中前 Concealed 组件；Damaged postfix 沿用 Authority、__runOriginal、原 Damage/非buff 判定，触发视效后仍 Reveal1.2秒。开火只调用Reveal，不发命中视效；闪避跳过/无效损伤不闪。不引入ToS相位、击退、眩晕、护盾吸伤触发规则。
- 命中序号ushort+年龄float追加现有服务器组件事件，每组件计时0.42秒并限流；客户端 ReadHitEvent 不重播同序号/写出时已过期/无效年龄，支持序号循环。离身/无效装备清除计时。协议新增字段，需要客户端服务端都更新本mod；未在高延迟联机实测。旧 aic_stealth_review_probe 单独安装Damaged postfix的临时脚本不再适用（新__state需要对应prefix），新probe安装完整OpticalCamouflageAI。
- CamouflageHitGlitch挂 Character.Draw postfix 世界阶段，沿用后续场景光照/遮挡。三遍当前人物/穿戴贴图有真实RGB位置错位，9彩线+7扫描横条+12白点；每帧随当前姿态、Collider.DrawRotation、相机旋转，屏外/隐藏/死亡等跳过，无RT/生产GetData。静态颜色数组及复用列表；回合Clear清采集列表。
- CharacterSpriteParts由原焚风Collect等价抽出，热成像改为调用共享采集器，增加Part.Depth供迷彩使用，焚风仍使用原0深度蒙版。尊重装备隐藏规则，不能称完整原生人物截图：特殊实时顶点变形/装饰/复杂alphaClip及手持武器未全覆盖。扫描线噪点仍独立图形，未按人物Alpha裁剪，也未做整人横条切片Shader。
- `%TEMP%/aic_camouflage_glitch_probe.py CLIENT Barotrauma.dll`：CLIENT全源0错、完整OpticalCamouflageAI/ForesightGridThermal挂钩安装卸载通过；生产Envelope/ReadHitEvent/Register测试重复、过期、NaN、限流、循环、Reveal隔离、禁用；实际GPU绘制RGB噪点、移动/90°姿态、本地范围与屏外剔除通过，原焚风GPU轮廓重叠/关系色仍通过。对应checks.cs仅在临时目录。
- `%TEMP%/aic_camouflage_network_probe.py SERVER DedicatedServer.dll`：SERVER全源0错、OpticalCamouflageAI挂钩通过，生产ServerEventWrite通过实际WriteOnlyMessage/ReadOnlyMessage验证Armed/reveal/seq/age、活跃/过期/未命中快照。临时probe初遇ReadOnlyMessage内构造访问限制，改反射构造后通过，生产无此构造调用。未启动实际游戏，下一步用户复测隐身受击、开火无故障、闪避无故障、磁吸各面、移动潜艇和旁人视角。

## 2026-11-10 最新：Time of Sins 受击电子故障特效研究（未移植）

- 用户问工坊 Time of Sins 隐身/相位装备受击电子故障效果能否用于 AIC 光学迷彩。本轮完成本地源码核查，只新增 Docs/Time_of_Sins_光学迷彩受击故障特效分析.md 和本交接；未修改生产代码、未编译/运行游戏。保持所有既有未提交修改，分支 compat/unstable-1.15.24，未发现项目 AGENTS.md。
- 工坊目录 D:/steam/steamapps/workshop/content/602960/3776732396，1.2.30/gameversion1.13.4.0。装备“联盟潜隐动力甲”TRCDB_phantom_armor；核心 CSharp/Client/PhantomGlitchVFX.cs，另外 CamouflageFade.cs、ShieldMechanic.cs。
- 只限 Character.Controlled、存活、穿该外衣且 TRCDB_phantom_camouflage>=1、有效非自身攻击者；DamageLimb postfix 和护盾吸伤入口调用，0.42秒期间不重启。AttackResult 参数实际未使用，不能宣称严格检查伤害。无攻击者环境伤害不触发。
- DrawFront postfix 三次 limb.Draw 红绿蓝同位置染色（不是实际RGB错位），禁用变形；9彩短线+7浅色横条+12白噪点，sin/seed哈希与渐隐程序生成。噪点未按Alpha裁剪，受击时仅捕获中心/包围范围，移动后不跟随；肢体染色则实时位置。没有人物切片Shader/全屏RT，colors数组逐帧分配；无性能实测。
- AIC OpticalCamouflageAI.Damaged 已服务端/单机权威过滤跳过攻击并检查Damage/非buff状态，然后Reveal1.2秒。接入时命中前记录迷彩状态；不能把所有Reveal当受击（开火也调用），也不能显形后再查Concealed。现网络只Armed+显形剩余时间，需要独立命中事件/序号支持多角色视觉。保持闪避/索敌/显形规则，别引入ToS击退眩晕等玩法。
- 建议实时跟随角色/磁吸姿态；轻量短线噪点版或进一步人物彩色合成横条错位版。焚风已有Alpha轮廓采集可借鉴，不能宣称已有全彩通用接口。下一步若用户要求实现，再做独立可配置受击VFX、同步和实际游戏检验；当前结论可以运用，无需ToS依赖。

## 2026-11-09 最新：棱镜过充能模块（已实施）

- 用户要求使用E盘指定overload图标创建棱镜配件：每发打空绝对电量，每电量基础1烧伤/.25热量积聚/.1破甲、不折射散射、原版目标上限3、金色较粗耀眼光束、reload+.5。
- 用户明确纠正：必须用原版maxtargetstohit，不要擅自按角色去重或添加墙体/角色限制。初版曾误加去重与限制，已完全撤掉；最终XML仅maxtargetstohit=3，PrismSplit/PrismSplitSystem后半与备份字节文本比较一致。今后不要将“三目标”改写成“三个单位”。
- 修改CSharp/Shared/Weapons/PrismNativeHitscan.cs、Items/Weapons/prism_sniper_rifle.xml、Particles/ParticlePrefabs.xml；新增Items/prism_overcharge_attachment.png（指定图原样复制512²）、Docs/棱镜过充能模块.md。备份 `%TEMP%/aic_prism_overcharge_20261109_232814`。保留其他未提交工作。
- BatteryHitscanWeapon默认BatterySlot0，原普通每发40点。新增PrismOverchargeModule（ReloadPenalty=.5、ProjectileIdentifier=aic_prism_overcharge），安装后选择独立射弹，EnergyToSpend返回整个非零Condition，开火成功后强制Condition0，发射快照能量乘入原品质/技能倍率。低于40仍可弱射，空电池不发。
- 临时将基础Reload加模块罚值交给原版Use处理，finally恢复属性；实际ReloadTimer通过原有IServerSerializable事件新增float同步，客户端读同样float。发射基础1.5→2.0秒，原生技能/品质仍适用；不长期叠加属性。
- 新射弹Attack系数burn1/heat.25/armorbreaker.1、native hitscan maxtargetstohit3、removeonhitfalse、1秒OnNotContained清理，无PrismSplit。三层金色halo9px/金白core4.5px/白芯1.5px，原命中gold_flash。附件现有槽扩展Containable标签。
- aic_prism_overcharge_probe.py CLIENT/SERVER全源0错、原PrismSplitSystem安装卸载通过；生产EnergyToSpend覆盖0.125/1/39.9/40/100/200/400/480、普通40点、空/非法；XML精确系数、原生3目标且无额外上限/去重、槽位/粒子/图标哈希检查通过。尚未实际游戏或联机射击/伤害/冷却/光束观感测试，无提交推送。

## 2026-11-09 最新：弹药槽电池余量修正射弹攻击可行性（未实施）

- 用户问能否读取弹药槽电池余量修正射弹攻击。本轮只读研究，没有修改武器功能或设定倍率。
- 本地普通batterycell、fulguriumbatterycell及AIC aic_fusion_battery都是Condition表示电量；百分比读ConditionPercentage/100（包括容量/品质差异）。PowerContainer是另一种储能模型，Charge与ChargePercentage独立于Item.Condition；本机PowerContainer.GetCapacity含天赋调整。已反编译 `%TEMP%/aic_battery_PowerContainer.cs`。
- AIC现成接入点BatteryHitscanWeapon（PrismNativeHitscan.cs）：从武器OwnInventory.AllItems选mobilebattery，要求Condition>=BatteryCost，base.Use成功后扣Condition；计算品质/人物技能/WeaponDamageModifier，生成回调传给projectile.Shoot。可在扣电前取真实供能电池快照并将电量曲线乘进倍率，回调仅用快照；多槽应指定电池槽/组件而不是取首个容器物品。
- 本机RangedWeapon原生也是最终倍率传Projectile.Shoot；Projectile.Launch会赋Attack.DamageMultiplier，并赋OnImpact中Explosion.Attack.DamageMultiplier。穿透、击退、弹速、射速、爆炸范围及独立StatusEffect需分别配置，不能宣称一个倍率改全部攻击属性。PrismSplit读原射弹Attack.DamageMultiplier传分裂子弹，TsunamiConduction也继承倍率。
- 必须区分按电量百分比衰减（不同容量满电倍率相同）与按绝对储能增伤（大容量可能更强，需要上限）。当前BatteryCost不足即不能开火；如果要低电量弱射/耗尽射击需另定义消费规则。按每发在服务端取值，开销只是已有电池查询和常数计算，无逐帧全场扫描需求。下一步等用户指定武器、曲线和低电行为再落实，不自动改所有电池武器。

## 2026-11-09 最新：焚风整人轮廓热成像试作（已实施，待游戏复测）

- 用户要求将焚风热成像改成整人描边、保留敌我色。新增CLIENT内部FoehnThermalOutline.cs，修改ForesightGridThermal.cs接入；典范网格与探测权限未改。修改前快照 `%TEMP%/aic_foehn_outline_20261109_173254`（原ForesightGridThermal）。
- GameScreen.DrawMap prefix在世界场景绘制前准备屏内目标蒙版，避免HUD中切RT丢掉背景。复用焚风0.1秒候选缓存，姿态每帧读取；目标当前可见肢体/装备贴图合到同一Alpha，再8方向2屏幕像素膨胀、ReverseSubtract原蒙版，只保留外轮廓。每角色独立RT，所以同人肢体交叠不画内边，不同人不合并。颜色敌红(255,75,75)、同队蓝(100,190,255)、其他友方灰白(235,245,255)，提高边缘透明度以清晰显示。
- 采用GPU Alpha-only BlendState：透明白清屏保留RGB白，Union合成Alpha、Maximum膨胀、Subtract反减；HUD以NonPremultiplied染色显示。无生产GetData/逐帧CPU纹理上传，无额外世界重渲染。蒙版scratch512²共用，角色RT按32/64/128/256/512档只增不缩，2秒未使用释放；大型屏内区域降分辨率，不丢大型目标。切RT/视口/混合/采样等状态finally恢复，回合结束Dispose所有RT。
- Collect借助本机Limb.CalculateDrawParameters计算装备真实原点/缩放/旋转，尊重ActiveWearingItems、HideLimb、HideOtherWearables和CanBeHiddenByItem。蒙版直接画贴图Alpha，未覆盖所有怪物的实时顶点变形、装饰Sprite和复杂alphaClip；特殊目标的轮廓精度需游戏复测。未把整人采集宣称已成为其他系统通用接口。
- 焚风Prepare失败时日志[AIC Foehn thermal outline]，回退旧敌我色肢体光晕。HUD仍走原热成像开关和ShowDeadCharacters，穿墙/HideInThermalGoggles沿用原焚风规则。
- aic_validate.py CLIENT/SERVER全源0错误。临时 `%TEMP%/aic_thermal_outline_probe.py`实际安装/卸载ForesightGridThermal含DrawMap新挂钩通过；创建隐藏测试窗口和真实MonoGame GraphicsDevice，直接使用生产Union/Maximum/Subtract进行重叠躯干/手臂合成、检查内部Alpha0、外圈可见、敌红RGB保持，全部通过。测试窗口已销毁，不是游戏角色或完整HUD/GPU场景实测。最后RT只增不缩改动后CLIENT编译/挂钩/GPU测试再次通过。
- 下一步优先游戏复测穿焚风开热成像：敌友颜色、肢体交叠、装备外形、磁吸旋转视角、巨型怪物、切开关/回合；记录帧耗时后再调整描边宽度/缓存。无提交/推送，保留其他修改。

## 2026-11-09 最新：镜内热融合瞄具可行性（未实施）

- 用户问能否借海啸镜内放大做通用镜内热融合瞄具模块。本轮只读TsunamiScope.cs、ScopeZoom.lua、卫戍者/武器/t3武器.xml和附件XML，未授权/实施新组件。
- 现TsunamiScope.Held限定TsunamiCharge；DrawMap postfix Capture读取renderTargetFinal（含AIC合成，finalizer恢复前）；RangedWeapon.DrawHUD prefix将场景source裁片放大到准星内180×86相对矩形，LensSteps1.5/2/2.5；滚轮同步三档CameraSteps。它是场景纹理再次取样，不是第二相机重渲染，视野外场景也不会凭空出现。
- 典范热成像在后续StatusHUD HUD绘制，当前scene截图不自动包含热成像。因此应另生成目标Alpha/关系蒙版，按与景物相同的source→destination映射叠入镜片并裁剪，再画准星边框；镜外不加热图，抬枪退出。只为镜内源区域可见目标生成蒙版可减少像素处理，但仍有目标姿态绘制成本。
- 现通用附件卫戍者/装备/装备物品.xml:aic_wardens_general_scope使用aic_attachment_scope、aic_attachment_ballistic_scope、aic_scope_zoom2x；t1武器的附件Containable接ballistic_scope。可做同标签融合瞄具并抽Scope组件/样式配置，需按武器准星配置镜片矩形和倍率，统一滚轮所有者。海啸当前只有弹药槽，若实际要可装模块需增加附件槽，不能让模块塞弹药槽。
- 现Lua ScopeZoom仅增加Camera.OffsetAmount，排除海啸和钩索；给新模块增加zoom tag本身不会得到镜内图像或热融合。应共用镜内渲染服务、热目标筛选；探测是否穿墙由瞄具独立配置，不默继承典范全能热扫描。UI开关/显示可客户端，电量/装配持久化若实现走服务器。
- 后续用户要求实现时，优先抽通用瞄具后加镜内融合样式；保留海啸原样式并正确处理磁吸旋转相机、源区域裁剪/屏幕边缘、动态倍率、装备ID与附件优先级。没有新增代码、测试或性能基准。

## 2026-11-09 最新：融合热成像与典范接口可复用性评估（未实施）

- 用户问整人蒙版能否做单位轮廓融合热成像、性能如何、现典范接口能否通用。本轮只读ForesightGridThermal.cs、ForesightGridMask.cs、ThermalView.cs及预视科技/装备/t3护甲.xml，未实现新渲染。
- 可以用正常画面/夜视+整人Alpha蒙版细描边+低强度填充。现典范是碰撞盒网格、非人物贴图轮廓：每潜艇Layer合并Shape，Mask256×256，常规CellSize16，0.3秒Rebuild/SetData、逐帧画纹理，WorkBudget262144、负载大增CellSize。颜色按关系覆盖，不保留独立角色ID；并非旧分享包所述大型怪物常规回退原版（当前仅绘制异常回退）。
- XML StatusHUD/ThermalGoggles开关可沿用；C# BeginHud写死aic_foresight_t3_armor=1、aic_wardens_gdf_foehn_powerarmor=2，还不是通用注册API。应抽目标筛选/关系/样式配置及renderer选择，网格/光晕/融合轮廓可共用。当前热成像Range常量5000，XML range800不能直接当新轮廓检测范围。HideInThermalGoggles被有意绕过，默认不查遮挡；更换显示样式不应暗改探测权限。
- 性能静态判断：现网格更新稀疏、成本低；精细轮廓需额外绘制可见目标肢体/装备到小蒙版及描边pass，比当前网格增加GPU绘制与状态切换。只做有限屏内区域、RT池/图集、GPU留存、不逐帧GetData、细描边少采样、目标候选可0.1秒更新但姿态每帧更新。多单位/巨怪按屏幕面积降分辨率和限制预算，不能报未经测试的FPS。1024² RGBA8基础纹理4MiB、两张8MiB只是容量算例非完整开销。
- FoehnDashAfterimages可借姿态/穿戴采集；其GetData是纹理蒙版首次缓存步骤，不能把这种GPU读回直接扩成每角色每帧。MonoGame RenderTarget官方说明确认GetData是CPU读回。后续用户授权实现时优先做共享蒙版渲染服务，并保证磁吸旋转相机投影正确；本轮没有做代码改动/基准。

## 2026-11-09 最新：Raze 2/3传送、尸体消散、护盾轮廓研究

- 用户要求研究本地Raze2和Raze3 Premium SWF的进场、灰烬消散和护盾只画合成轮廓的原理。本轮仅新增研究报告`Docs/Raze2与Raze3_人物特效实现分析_2026-11-09.md`与交接，无功能实现。
- 用本地JPEXS `E:/Intrusion.2.Build.42885/analysis/tools/ffdec/ffdec.bat`为Raze3启用autoDeobfuscate导出543脚本成功（临时aic-platformer-ai/raze3-clean/scripts），swf2xml成功（raze3.xml约168MB），两份SWF30fps。
- 两代状态GlowFilter均挂人物父容器（Raze2状态类unit.MC.filters；Raze3 Status.MCfilters→Unit.mc.filters）。整人合成Alpha后发光，所以肢体交叠内部不单独描边；护盾有内外辉光，不是严格只有外圈。核对AIR SDK官方filters缓存文档支持机制。
- 两代spawn为BH逐帧位图缓存动画，20帧约0.67秒；teleport在起终点播smoke_big/spawn/音效并逻辑瞬移。Raze3另有Unit_1382帧286–316人物变形/Alpha/显隐进场，311帧解锁运动。BH正确spawn子资源：R2符号1811帧28→1709；R3符号2017帧72→2014。初步timeline摘要缺RemoveObject并记录label前状态，不能引用其子资源结果；报告已用完整帧XML/修正原始标签复核。
- Raze2尸体4秒后100×100截图，扫描原色非零像素，销毁物理身体，每帧随机抽40像素上浮（2–7px/帧，5–30px后删），橙Glow；单target串行队列/低画质跳过。Raze3普通PhysActor5秒后直接销毁，完整脚本未见同一像素拆解，不能从残留evaporate字段推断启用。
- 借鉴建议整人GPU蒙版统一描边；AIC FoehnDashAfterimages已有Part捕获但仍逐Part绘制，不能直接称已有整人蒙版。死亡建议一次截图+GPU溶解+少量粒子。未运行Flash画面对照，无新功能修改或提交。

## 2026-11-09 最新：投矛尾迹加粗与分段接缝修正

- 用户截图反馈空气尾迹过细、出现分段点。本轮修改SpearlauncherTrail.cs及SonicRefraction.cs，备份 `%TEMP%/aic_speartrail_smooth_20261109_164843`；水下粒子/伤害/XML未动。
- 原逐段GUI.DrawLine改为共用接头的连续三角带，屏幕坐标保留小数；RibbonSide计算有上限的miter偏移，共享左右边缘消除独立线段端帽/像素接缝。漂浮节点仍30px，但每段四次采样CatmullRom上浮速度，避免随机速度形成明显折角。
- 空气亮芯由1.2改2.4世界像素（最小屏幕1.4px），柔化外沿由3.5改8世界像素（最小屏幕4.5px），alpha只作用透明度而非再次压暗RGB。寿命仍0.4秒；递归水面裁剪保留。SonicRefraction在SpriteBatch外使用已有BasicEffect绘制，恢复纹理开关/混合状态。
- aic_spear_ribbon_probe.py CLIENT全源编译0错误，新尾迹/SonicRefraction真实安装卸载通过；生产RibbonSide在水平/垂直/斜线/小数坐标/重复点/急转角下法线、宽度、有界检查通过。初次Color重载歧义已修正int alpha。仅客户端变更，未重复无关服务端检查。尚未游戏/GPU视觉复测，下一步看截图同位置有无接点与宽度是否合适。

## 2026-11-09 最新：投矛器步枪漂浮尾迹与水下气泡柱

- 用户要求卫戍者/武器/t2武器.xml投矛器步枪射弹使用类似Raze2 .50的变弯残影、稍短；随后明确水下改为细密气泡柱，覆盖最初“水里不绘制”的要求。
- 新增CLIENT插件SpearlauncherTrail.cs，仅拦aic_wardens_spearlauncher_tungsten_round的Projectile.LaunchProjSpecific。使用原版DoHitscan提供的世界起止点，不改伤害和碰撞；ConditionalWeakTable防同射弹重复回调。空气节点约30px、随机上浮12–30px/s、0.4秒线性淡出、灰外层/亮内层；最多512节点/64条。EffectAnchor随潜艇移动，水面逐段裁剪（递归到6级）。
- 水下沿路径约5px间隔生成窄气泡柱，最多512间隔/发；新粒子aic_spear_microbubbles用原版气泡图集，约2.5–6px，0.4–0.5秒寿命、Water绘制。跨水面一发分段显示两种效果，船外按原版环境视作水。
- SonicRefraction已有场景合成路径增Active/Draw接入；目标XML移除旧tracerfirearm emitter并注释说明；Particles/ParticlePrefabs.xml新增粒子。备份旧XML/粒子/合成文件 `%TEMP%/aic_speartrail_20261109_162640`。
- 双端aic_validate.py编译0错误。新增aic_speartrail_probe.py CLIENT编译、新尾迹与SonicRefraction真实挂钩安装/卸载通过；初次清理读取GameMain导致离线未初始化异常，现Clear接受会话参数、Dispose不访问GameMain，复测exit0。XML解析、新粒子唯一且Water、hitscan保留、旧emitter删除检查通过。
- 尚未游戏视觉/GPU/联机实测。下一步复测空气上浮淡出、水下窄气泡、跨水面、移动艇/旋转镜头、命中终点和多人射击。无提交/推送，其他未提交修改保留。

## 2026-11-09 最新：平台遮挡潜行视觉察觉

- 用户要求平台阻挡潜行伪装察觉、让吊挂玩家不被上方视觉识破，但不改变正常索敌。本轮仅修改OpticalCamouflage.cs及本交接。
- Discover的未知目标visual分支增加PlatformOccludesRecognition，且仅source.Concealed==true时执行；已知目标分支提前返回，RawVisible/Unobstructed/原版CanSeeTarget及声音积累未改。从观察者眼睛到目标躯干（不按伸过平台的手）检测启用、未删除且有Body的IsPlatform结构；使用CollisionPlatform射线，同艇只查该艇坐标系、跨艇检查世界与加载潜艇坐标。
- 平台只消除视觉贡献，不清除已经积累的察觉，不阻断声音，不使已知敌人立刻忘记玩家。aic_validate.py CLIENT/SERVER全源编译0错误。尚未游戏实测吊挂、平台边缘露出、声音暴露/既有战斗目标；优先复测这些条件。保留所有未提交工作，无提交。

## 2026-11-09 最新：切换奔跑误蹬离与推进包局部方向

- 用户报告ToggleRun后只按W也蹬离；推进包WASD未跟随身体转向。本轮修改MagneticWallWalk、MagneticBoots、SpacePropulsionBackpack，保留所有未提交修改。
- 已查本机Character.IsKeyDown：本地Run遇ToggleRun直接true；网络InputNetFlags.Run同样包含ToggleRun。因此本地蹬离直接读取user.keys[Run].Held（按键绑定的实际Held），配合Up与组合按下边沿；服务端不再从合并的Run推断蹬离。MagneticBoots新增IClientSerializable单次蹬离事件，服务端验证装备归属、开关、意识状态后入队，Update再验证贴面、非换面、双腿、模拟权限；本地仍预测蹬离。普通奔跑/推进加速的切换奔跑语义未改。
- 推进包非AI的WASD用PlayerThrustDirection(input, collider.Rotation)转换至身体局部基：W头顶/S脚底、A/D局部横轴，不按Dir左右镜像；AI导航、世界速度刹车保持原逻辑。镜头不重复旋转输入。
- aic_stair_probe.py CLIENT/SERVER全源编译与五组挂钩、旧回归通过。新增aic_input_frame_probe.py验证生产方向函数在0/90/180/-90/30度的往返及模长。尚未实际游戏/多人网络事件回归；优先测试ToggleRun松Shift按W不蹬、实际Shift+W蹬离、侧墙/天花离墙后推进、AI导航不偏转。

## 2026-11-09 最新：斜扶梯阻挡磁链/跳跃/磁吸

- 用户要求磁链背包穿戴时忽略图示斜扶梯（包括NPC），修跳落扶梯卡布娃娃，以及磁吸在结构边缘误转向扶梯。此处是Structure.StairDirection非None的斜楼梯，不是Ladder物品。
- 新增StairTraversal.cs插件：按角色过滤Ragdoll.OnLimbCollision及GetFloorY的射线回调。穿戴MagneticChainPack（不限开关和玩家/NPC）、磁吸Active/Drifting时忽略扶梯碰撞/地面；普通跳跃Air上升时忽略、下降保留胶囊原版落地，只忽略空中姿态的肢体碰撞。普通未装备行走不变，不禁用共享楼梯Body。
- Native GetFloorY(ignoreStairs=true)仍先把扶梯记入standOnFloor，故不能仅改参数。插件安装时按方法签名发现恰好一个GetFloorY闭包射线回调，缓存其Ragdoll字段，prefix对目标角色扶梯返回-1；发现失败会卸载并抛出，不静默只装一半。双端实际挂钩检查通过。
- SurfaceMotion.SupportAvailable和Clear排除扶梯，HumanJumpClimb的7处墙/沿/净空射线排除扶梯，新增Airborne状态查询；MagneticChainPack.AI.AnchorEntity排除扶梯，统一用于玩家抓点/NPC支撑探测。平台和关闭门仍保留上一轮支持。未改XML。
- 修改HumanJumpClimb、SurfaceFrame、MagneticChainPack.AI；新增StairTraversal。备份 `%TEMP%/aic_stairs_20261109_131550` 包含前两个及未改GroundAdhesionRelease，不含AI文件原快照。保留所有未提交工作。
- `%TEMP%/aic_stair_probe.py`在既有support_kick_probe基础上增加StairTraversal安装/卸载；CLIENT/SERVER全源编译0错误、新旧五组插件挂钩、既有运动数学/简化物理检查通过。未启动游戏，不能宣称楼梯碰撞和NPC寻路已实测。下一步复测穿戴背包开关两态穿梯、NPC沿原路径行进、跳跃上穿/下落楼梯及截图贴墙转角；高落差正常冲击仍走原版。

## 2026-11-09 最新：外角加速、平台/关闭门、失重蹬离

- 用户报告大于180度外角慢，要求平台/关闭门磁吸和失重蹬跳。本轮修改SurfaceFrame、MagneticWallWalk、GrappleWallPose；备份 `%TEMP%/aic_surface_support_20261109_130547`。保留未提交修改。
- 原HumanJumpClimb.Valid明确排除World.Gravity.Y >= -0.1，未改普通跳跃。新增磁吸贴面Run+Up组合按下边沿（默认Shift+W）蹬离：非换面、双腿有效、可模拟时，将法向速度至少提升到3m/s、保留切向/更快向外速度，所有身体加同一速度增量；Detach保姿并0.65秒禁止重吸。空中/长按不连跳。W仍保留原沿墙输入，Space仍布娃娃。
- 外角跟踪增益8→16、限速2.5→4m/s、响应12→20，跟随误差门槛0.12→0.2米；旋转速率/碰撞净空预检与逐步检查未撤销。简化跟踪模型90/120/150法线转角从1.27/1.70/2.12秒降到0.50/0.67/0.83秒；这些不是游戏实测耗时。用户说的>180度是外侧夹角，内部仍采用最短法线转角。
- SurfaceContact.Wall由Structure推广Entity（保留字段名兼容调用）；探测类别新增CollisionPlatform，允许平台作为支撑且纳入净空。SupportAvailable统一验证结构或关闭Door物品：!IsOpen、!IsBroken、OpenState<=0.01、无库存、同潜艇、Body启用。普通物品仍只遮挡不能吸附。磁吸每帧、钩索贴墙更新均检查支撑有效性，门开启/损坏时释放。
- `%TEMP%/aic_support_kick_probe.py` CLIENT/SERVER编译/真实挂钩及既有绳长/姿态检查通过，客户端准星检查通过；新增12法线生产KickVelocity不变量与外角跟踪模型双端通过。尚未游戏实测门动画、平台上下表面、Shift+W与联机蹬离。
- 后续复测：平台/关闭门吸附、开门释放、各墙面Shift+W蹬离和保姿、长按不连跳、外角速度。没有提交/推送。

## 2026-11-09 最新：凸外角换面与离墙保姿

- 用户要求图示大于90度的外角能过渡、脱离墙/顶不立即回正。修改MagneticWallWalk、MagneticBoots、MagneticSurfaceCamera；此前快照 `%TEMP%/aic_outercorner_20261109_095736`。未提交，保留其他修改。
- 当前支撑和普通换面均失败后，沿移动方向在脚下侧下方探测凸面，允许法线转角至150度，拒绝180背面；用旧/新真实平面交点约束邻接距离。CornerPosition围绕交点按极坐标插值，12段胶囊净空预检，实际更新保留当前位置旋转净空检查和位置跟踪滞后限制，最多4秒受阻退出，不穿角直线传送。
- Detach独立于Reset：自然失去支撑、换面受阻超时、远端face0时捕获当前PoseFrame/身体偏移，进入Drifting。停止吸附推进和局部重力，跳过原版游泳驱动，腰胸头脚保姿且MoveToPos补偿漂浮速度；镜头选择开启时跟随保留PoseFrame。重新Enter、关靴/关走墙、恢复重力、入水、布娃娃、钩索接管等退出，传送/移除仍完整Reset。FaceCode仍0表示脱离，未新增网络字段。
- `%TEMP%/aic_outercorner_probe.py`增生产CornerPosition的±90/120/150度端点、半径、连续性检查；SERVER通过。CLIENT运行此前posture_regression_probe编译/挂钩、绳约束、自由躯干简化模型、准星检查通过。没有完整场景/联机实测，外角探测及身体碰撞仍需玩家试图示位置；不要把弧线数学检查当作场景验证。
- 下一步优先玩家复测：图示外角左右方向、120/150斜角、墙/顶离开后保姿、镜头开关、重新吸附、恢复重力/空格/钩索接管。若外角失败查候选命中与净空路径，勿撤销碰撞检查。

## 2026-11-09 最新：磁吸顿挫/周期回正及悬挂折腰

- 用户复测上一轮后报告一步一顿、墙/顶周期回正、钩索髋部折叠。本轮只改 MagneticWallWalk.cs、GrappleWallPose.cs 和文档，保留所有未提交修改；备份 `%TEMP%/aic_posture_fix_20261109_092734`。
- 磁吸胶囊由速度控制器定位，却又被 AfterPhysics 施加9.82补偿重力，平滑速度控制存在约0.1米静差，达不到原5厘米完成阈值。现只给肢体补偿重力，胶囊由控制器驱动；角度完成即结束换面、剩余贴面位置由正常控制接续；无角度变化无需重复净空检查。保留真实旋转净空与受阻超时退出。
- 当前面中心射线失败时，在胶囊半径内补左右射线（偏移最多0.1米），须真正命中同档结构支撑；没有恢复空中定时驱动宽限。
- 自由悬挂SupportBody在腰部物理连接外补腰/胸/头SmoothRotate和胸/头MoveToPos，替代被跳过的原版UpdateSwimming姿态支撑；不传送肢体、不改持枪手和摆荡参数。
- 新 `%TEMP%/aic_posture_regression_probe.py` 双端编译0错误、四插件挂钩通过。30/60/120Hz复现旧重力控制误差并检查修正；真实Farseer三体测试改自由腰胸转动+初始偏转，以原版MoveToPos/SmoothRotate公式模拟支撑，60秒检查姿态/腰部连接。测试首次因旧fixture密度与指定质量不一致导致惯量错误失败，改为按质量建fixture后通过（最大分离0.001435米）。这是简化模型，不是完整角色或直接调用SupportBody的测试。
- 原有绳长/释放/镜头投影检查仍通过。全库diff --check有既有无关空白问题，未清理。尚未游戏实测：下一步复测平地持续步行、墙/顶停留超过数秒、换面、悬挂W/S与摆荡；如仍顿挫，记录具体Reset原因及动画/物理调用顺序，勿继续盲加宽限。无提交/推送/新线程。

## 2026-11-09 最新：角色下坠刷新、离墙游泳、准星旋转、换面瞬移

- 用户游戏实测指出：上一轮RopeJoint只固定胶囊/枪，可见身体仍反复下落刷新；失重离墙短暂游泳；旋转镜头准星不对；换面瞬移。本轮已针对四项修改，但尚未玩家复测。
- 根因原版UpdateSwimming包含躯干跟随，AIC将其跳过却未替代自由悬挂身体支撑；Ragdoll离胶囊过远会SetPosition。新增`GrappleBodySupport`（同GrappleWinchConstraint.cs），RevoluteJoint连接腰/胶囊；GrappleLocomotion.End在自由悬挂建立、有保姿时释放、ReleasePose统一清理。远端使用MoveToPos。
- MagneticWallWalk.Reset清swimmingStateLockTimer、movement、TargetMovement，swimming恢复真实inWater并释放姿态拉关节；保留惯性。当前/邻面都丢失时立即停止驱动，取消0.225秒空中驱动宽限。
- 原版RangedWeapon.UpdateHUDComponentSpecific的cos/sin方向不考虑镜头旋转。MagneticSurfaceCamera新postfix通过实际Camera.WorldToScreen投影修准星；UpdateLocalCursor原版ScreenToWorld正确，未额外反转鼠标。生产ProjectCrosshair可独立检查。
- MagneticWallWalk.Enter移除SurfaceMotion.Rotate，改记录偏移/角度，胶囊限速移动+净空校验逐步转角，肢体目标与角度平滑过渡；最短0.25秒、受阻1.5秒退出。PoseFrame区分渐变角和目标Frame。过渡暂停步态/翻身；MagneticBoots.WallFlip使用PoseFrame。
- 编辑五文件：GrappleWinchConstraint、GrappleWallPose、MagneticWallWalk、MagneticBoots、MagneticSurfaceCamera；备份`%TEMP%/aic_motion_feedback_20261109_090344`（含未改的TractionGrapple）。保留此前未提交修改，无提交推送。
- 最终CLIENT/SERVER编译0错误、四插件挂钩安装通过。`%TEMP%/aic_motion_feedback_probe.py`=真实Farseer旧绳长检查+胶囊腰躯干三体60秒额外受力（最大分离0.001440米）+释放无自有关节残留；客户端实际Camera与生产ProjectCrosshair在0/30/60/90/180/-90度往返通过。不是完整角色游戏实测，不能宣称玩家问题已全部验证消失。
- 原版新反编译副本`%TEMP%/aic_motionfix_*.cs`及脚本aic_motionfix_review.py。详细说明见`Docs/钩索与磁吸行走.md`最新段落。下一步优先玩家复测；若仍异常，基于现象定位完整角色更新顺序，不再把单物理体检查当成全玩法保证。

## 2026-11-09 W/S绳长悬挂弹动修订

- 用户实测W/S指定高度有轻微皮筋式上下弹动，要求参考Hidden Deep解决。已将自由悬挂收放绳从物品Update径向速度修正改为本机Farseer原生RopeJoint，新增`CSharp/Shared/Movement/GrappleWinchConstraint.cs`，修改`TractionGrapple.cs`；保留其他未提交工作。
- 约束连接主胶囊中心和无形状的运动学辅助锚Body，使用穿戴者潜艇坐标及相对锚速度。W/S更新关节MaxLength，原版Rope继续仅负责绘制/断绳。贴墙/失重磁吸/持续牵引接管时释放关节，Release负责断绳/死亡等全部退出清理。
- 客户端和服务端全源编译0错误、四组运动插件真实安装通过。`%TEMP%/aic_winch_joint_probe.py`直接运行生产GrappleWinchConstraint和本机Farseer World，30/60/120Hz×质量1/80/1000下收放/后续外力/悬挂、松绳、摆荡、移动锚点、释放重建通过。稳定波幅阈值0.002米，输出6位小数为0。完整角色动画与联机尚未实测。
- `RopeCorrection`已移除：旧aic_grapple_surface_probe.py / opt探针引用旧方法，不能直接用于当前全源；最新使用winch_joint_probe。旧摆荡公式参数保留。
- 初次编译纠正了BodyType命名空间FarseerPhysics；运行探针发现本机Body必须先加入World再SetTransform，生产和测试均已修正，最终检查通过。无遗留运行进程。
- Hidden Deep本机元数据确认ropeFakeBody、腿部Prismatic/RevoluteJoint、coiled_NeededLength；尚不能证明主绳关节类型完全一致。详见`Docs/钩索与磁吸行走.md`最新段落。
- 修改前`TractionGrapple.cs`备份`%TEMP%/aic_winch_before_joint_20261109_083505`。无提交/推送。

## 2026-11-09 磁吸与钩爪优先优化

- 用户授权落实审查中的姿态退出、换面滞回和低风险开销优化。仅修改 GrappleWallPose、SurfaceFrame、MagneticWallWalk、TractionGrapple 四个运动文件，保留此前未提交工作。
- 钩爪保姿到期/落地及支撑墙失效均调用 ReleasePose，释放旋转锁；保持 S 延长空中保姿的既有行为。未调整摆荡参数与步态。
- 磁吸探测保留当前姿态直到实际法线偏离超过20度（原最近档边界15度，增加5度滞回）；真实接触法线仍用于投影和速度，网络面编码不变。
- 无钩爪接管时不分配动画 Saved；移除贴墙扫描临时单元素数组；合并同帧 GrappleForceControl 查询；缓存12面基向量、角度和编码，磁吸候选遍历使用预设。
- 修改前四文件备份：`%TEMP%/aic_movement_opt_20261109_002720`。新增临时检查 `aic_grapple_opt_probe.py`，覆盖12面的双向14/16/19/21度选择及回切滞回，同时保留绳长、摆幅、斜面投影检查。CLIENT/SERVER编译0错误及数学回归通过。尚未游戏实测姿态退出和斜面换面，不承诺帧率提升。
- 本次没有做失重换面整套肢体的平滑重构，也没有增加钩爪联机状态同步。

## 2026-11-09 最新任务：三个独立本地mod适配1.15.28

- 用户要求适配本地Space Environment、Neural Clone Chamber、APNG Texture Support。克隆舱可以用主体已有适配，重点义肢保存。已完成修改，未游戏实测；主体AIC功能代码本轮未改。
- 三目录位于AIC同级，没有Git仓库；原完整备份在`%TEMP%/aic_three_mods_before_compat_20261109_000044`。未发现各自AGENTS.md。新建根ModConfig显式加载新版LuaCs原版内部访问程序集，APNG仅客户端；旧RunConfig保留；三包gameversion=1.15.28.0，Space/APNG modversion0.1.1、NCC1.0.6。
- Space修VentRefill.cs：原版内部OxygenGenerator用于字段及补丁状态签名会CS0051/CS0052，改存object原引用、方法内再转原类型。其他算法未变。
- NCC同步主体AIC三个CS改动：Persistence先CharacterHealth.Load恢复断肢，再SpawnInventoryItems穿戴义肢；CloneAI增加基于本体队伍位置的切人；CloneChamber增加克隆身份卡/访问权限。保留ncc前缀与旧快照，不移植AIC机械人回收内容。规范化比较后只剩机械人回收差异，属有意保留。
- APNG原代码已兼容，核对1.15.28 Sprite初始化/懒加载仍到LoadTexture，保留播放解码代码，只迁移加载配置和版本声明。各modREADME已更新，详见`Docs/独立本地模组适配_2026-11-09.md`。
- 验证：Space和NCC双端Emit/Harmony实际安装通过，APNG客户端Emit/Harmony通过。原版健康保存/载入确有severedjoints，NCC编译后健康先于装备加载；太空气体与APNG解码行为检查通过。未真实LuaCs服务/网络初始化、未进游戏测义肢跨回合或GPU显示，不能声称全玩法已测。
- 临时工具aic_local_mod_compat_probe.py、aic_mod_behavior_probe.py、aic_mod_runtime_review.py、aic_clone_diff_review.py均在TEMP。离线工具拦截LuaCs日志且不运行依赖游戏服务的OnLoadCompleted；早期未隔离日志的探针曾触发离线插件服务异常，已修正测试工具，旧进程全部结束，不是生产运行结论。

## 2026-11-08 再次反馈：失重步态已正常，修布娃娃与回墙，加入斜面

- 用户游戏确认失重行走已正常。新增要求：墙/天花板按其布娃娃键空格应继续磁吸；钩索升降跳离后回墙不要生硬吸附/重排肢体；加入水平垂直之外30°/60°预设面，遇到角度墙选择最近档位。
- 东方本地`GravityFrame`/`GravitySurfaces`仍仅四个正方向与四种特殊墙，未实现斜面。本轮AIC新增12方向（30°步进，包含所有镜像/倒置），旧4网络代码保留。
- SurfaceFrame/SurfaceContact增加最近角度和真实法线。姿态/镜头用预设角，脚底投影、真实切线速度及局部支撑力用实际碰撞面。SurfaceMotion.Probe接受前方偏移以探测承接斜面；90°大外凸角仍未承诺支持。
- MagneticWallWalk取消“布娃娃键=松脱”；MagneticBoots.NeedsFootAnchors包含按键与强制布娃娃，继续建立脚关节且停步态。开关可主动松脱。相邻30°/60°面最短0.15秒换面，大转角保留0.55秒。
- GrappleWallPose移除回墙时的SurfaceMotion.Rotate整套重排；记录当前姿态偏移，以约0.35秒平滑过渡，胶囊逐步转向且检查净空，法向/升降速度缓动；也支持斜墙向上切线升降。TractionGrapple仅传入dt配合缓动。
- 本轮编辑上述5个CS与两份文档，保留其他修改，不提交。修改前快照`%TEMP%/aic_grapple_before_slopes_20261108`。扩展`aic_grapple_surface_probe.py`覆盖12方向、±14°选档、真实面投影/切向速度、斜墙绞盘。
- 最终CLIENT/SERVER均0编译错误，全部运动挂钩安装及12方向/真实斜面投影/绞盘等检查通过，进程正常退出。没有游戏复测本轮布娃娃、回墙和斜面，不要声称玩法已验证。

## 2026-11-08 后续修订：根据玩家实测修正钩索与失重行走

- 用户明确反馈第一版不好：摆幅过猛、入墙乱摆/迟钝、上拉跪墙、S下降自动脱墙，失重倾斜与腿频过快。要求直接看本地Hidden Deep，恢复旧屈膝上拉，只有主动A/D才跳离并暂留原姿态；允许失重局部重力补偿。
- 已直接分析`E:\SteamLibrary\steamapps\common\Hidden Deep\hdeep.exe`（版本0.97.69）：BlitzMax类`Miner_Movement.ogm_HookRope_OnRope`在0x8f04cb，左右切换分支设`rockForceTimer`65，再有限次排队施加±8横力。完整依据记在`Docs/钩索与磁吸行走.md`，未声称还原了全部原版手感/物理单位。
- 修改TractionGrapple：1.08秒有限蹬摆、0.9米/秒²驱动、轻微阻尼和输入能量限制；离线交替前五次峰值8/15/22/28/34度。修改GrappleWallPose：墙面锁定不再依赖持续绷绳；新按离墙方向才跳离；恢复CurrentSwimParams与旧MoveToPos/FootIK微屈膝。墙上用绳长变化率换算竖向速度，法向保持距离并抵消各肢体实际重力，不再由单向绳约束争夺脚下支撑。
- 修改MagneticWallWalk、MagneticBoots、SurfaceFrame：站立参数在Pose内部确实切到站立读取；局部向墙重力在Ragdoll.UpdateRagdoll后施加，胶囊锁定表面正交角；包含地板初次吸附，按实际位移驱动腿频，速度1.8/3米每秒。
- 本轮仅编辑上述5个CS及两份文档，其他既有修改保留。修改前6个CS快照在`%TEMP%/aic_grapple_before_revision_20261108`。临时反汇编脚本`hidden_deep_rope_review.py`和onrope/ropeinput汇编也在TEMP。
- 离线CLIENT/SERVER编译、挂钩、绳长、有限蹬摆和墙面升降数学检查已通过。本轮没有游戏内复测，不能说玩家反馈全部已实测解决。下一步优先玩家复测，按现象局部调整，不再从编译通过推断玩法正确。

## 2026-11-08 最新增补：钩索与失重磁吸已获授权并实现第一版

- 后续用户已明确要求实现：钩索左右摆荡、有重力脚踩墙升降、跳离后保持横向微屈膝便于放绳速降，以及失重磁吸清醒步态、四向内角换面和可选镜头旋转。有重力攀墙不转镜头。允许先在地上开枪后拉起，不要求爬墙途中换枪/重新发射。
- 新增：`CSharp/Shared/Movement/SurfaceFrame.cs`、`GrappleWallPose.cs`、`MagneticSurfaceCamera.cs`；修改TractionGrapple、MagneticWallWalk、MagneticBoots、GroundAdhesionRelease、HumanJumpClimb（仅增加挂绳互斥条件），以及钩锁枪和磁吸测试甲XML。原有其他未提交修改保留，未提交/推送。
- 新钩锁默认收放模式：保持瞄准，W收S放，滚轮调收放速度；A/D空中摆荡，贴右墙A/贴左墙D跳离，S保持微屈膝放绳下降。持续牵引模式仍可切换。绳约束保留切向速度，MaxLength只用于断绳距离。
- 失重磁吸镜头默认开启，可在测试甲UI关闭；开启时A/D沿面，关闭时WASD按世界方向投影。支持四个正方向及内角，不是任意斜面/外凸角。保留失控脚部吸附，主动布娃娃键可松脱。
- 双端全源编译及新Harmony实际安装检查通过；离线真实数学检查覆盖松绳/单向约束/切向惯性/60秒钟摆。尚未做任何游戏内或多人实测，不要声称物理与外观已实测正确。
- 说明及下一步：`Docs/钩索与磁吸行走.md`。优先游戏复测地面发射拉起、贴墙、跳离速降、失重内角和多人朝向，基于实际现象局部调整。
- 临时工具：`%TEMP%/aic_grapple_surface_probe.py`，CLIENT Barotrauma.dll / SERVER DedicatedServer.dll；`aic_movement_native_review.py`及对应原生类型反编译文件。仅离线编译/挂钩，不部署游戏DLL。
- 中间只读研究另存在同级`../Docs`：横版AI、电击、状态接口性能、钩索设计。原交接下方的“等待切换、不开发”是更早历史限制，后续明确实现指令已更新授权。

更新时间：2026-11-08（Asia/Shanghai）。

## Reactivation Prompt

```text
使用 $context-handoff 从本交接继续。先读取 D:\steam\steamapps\common\Barotrauma\LocalMods\Abyss In Conflict\AGENT_HANDOFF.md，检查当前仓库状态，确认哪些结论仍适用，不要假设能访问旧聊天。

最近完成了潜行代码审阅、小范围近战破隐修正、声音与视觉察觉相加，以及两份 1.15 中文资料的本地复核。近战秒杀偶发破隐仍未经游戏内复测确认；武器技能增强潜行、敌人视距浮动仅讨论可行性，未获具体数值实施要求。

用户要求交接后停止开发，等待其切换；不要自动提交 Git、创建线程或开始新功能。收到继续指令后按交接的下一步处理，保留所有现有未提交改动。
```

## Context

- 项目/仓库根目录：`D:\steam\steamapps\common\Barotrauma\LocalMods\Abyss In Conflict`。
- 聊天宿主 cwd：`C:\Users\陈昱锟\Documents\Codex\2026-10-15\new-chat`，它不是 AIC 仓库。工具调用应显式设置 AIC workdir。
- 分支：`compat/unstable-1.15.24`，跟踪 `origin/compat/unstable-1.15.24`；交接时 status 未显示 ahead/behind。
- HEAD：`0162599 Fix unstable charge bindings, weakpoint ranking, effects and clone prosthetics`。
- 工作区：大量既有修改和未跟踪文件。交接前 tracked diff 为 31 个文件、287 行新增、154 行删除，另有许多未跟踪功能文件；这些绝不是本轮全部新增。
- 游戏：`D:\steam\steamapps\common\Barotrauma`；当前 Barotrauma.dll 文件版本 **1.15.28.0**，产品版本 `1.15.28.0+09e024630503bf08402978ed937bd8711a0abc8b`。
- LuaCs 插件：游戏 `LocalMods\LuaCsForBarotraumaPlugin\Windows\Client` / `Server`。
- 研究文档目录：`D:\steam\steamapps\common\Barotrauma\LocalMods\Docs`（仓库外的同级目录，交接时报告也在这里）。
- PowerShell；文件系统不受限。不要设置 sandbox_permissions。
- 工坊下载目录：`D:\steam\steamapps\workshop\content\602960`；已安装工坊目录：`%LOCALAPPDATA%\Daedalic Entertainment GmbH\Barotrauma\WorkshopMods\Installed`。

### 最新用户意图与限制

1. 检查 sol6.1 潜行实现的性能、可读性、逻辑，关注近战秒杀后仍破隐。
2. 已明确要求声音与视觉独立贡献、叠加察觉进度；已经实现。
3. 问武器技能能否增强潜行、敌人视距能否使察觉距离在上下限之间变化；只要求可行性说明，**尚未实现**。
4. 阅读两份他人整理的 1.15 文档并检查遗漏；已完成研究报告。
5. 最新明确指令：保存根目录 AGENT_HANDOFF.md，已有先读；不提交 Git、不创建新线程；保存后停止开发等待切换。本文件之前不存在，因此本次新建。

### 用户偏好 / 项目指导

- 中文沟通，行动直接，避免反复确认和过量“防御性测试”。不宣称做过实际游戏测试。
- 用户不喜欢 Python 脚本直接写生产代码；使用 apply_patch。临时 Python 做程序集反编译、编译检查可以。
- `Get-Content -Encoding UTF8`，避免中文乱码。搜索优先 rg；Windows 下不要把带 * 的文件路径直接交给 rg，应目录配合 -g。
- 不批量格式化、不撤销无关改动、不升级项目依赖、不自动提交/推送。
- 没有发现适用的 AGENTS.md；本轮检查根、LocalMods、common、steamapps 近级路径也没有；README.md 未发现。不要将 AGENT_HANDOFF.md 当作用户的新开发授权。
- 本次明确调用了 `C:\Users\陈昱锟\.codex\skills\context-handoff\SKILL.md` 并读取 references/handoff-template.md。用户禁止新线程的指令优先于技能默认创建线程流程。
- 最新开发者规则禁止未经用户或项目明确要求主动派生子 agent。本轮未派生 agent；环境里可能显示以前的 penetration_benchmark / penetration_review 名称，不要擅自重启。

## Completed So Far

### A. 边沿攀爬代码说明（只读，较早完成）

读了 `CSharp/Shared/Movement/HumanJumpClimb.cs`，解释跳跃、磁靴攀墙、吊挂、平台下横移、抬腿上沿和恢复站立。

- 物理驱动与程序姿态，非预制动画片段；普通跳跃和攀边无需磁靴，竖墙攀爬需要。
- 手部周围 8 条探测射线，Structure 顶面、双手空闲、可接近；新按 W 才开始上拉。
- MantleStage：-1 吊挂、0 提升收腿、1 向内并支撑前腿、2 后腿上台与低姿态、3 起身恢复。
- 平台下 A/D 横移 0.55m/s，交替手部，检查支撑与身体空间。
- 自动锁双手/左手阻止切双手武器掉落；上沿、滑铲锁朝向，平台下双手空闲时可转向。
- AI 被排除；主要接受 Structure；没有单独 MantleStage 网络同步。
- 本次最新工作没有再改该文件；其 git 修改来自更早任务。

### B. 潜行审阅与局部修正

用户确认复现条件：**XCOM 超聚变之刃**，同时有无形杀手与无声暗影、闪避斗篷、光学隐身，单刀秒杀敌人，无连挥、无同时挨打；其他敌人未察觉，却在命中瞬间显形。

确认主动 Reveal 主要来自 InvisibleKiller 的攻击失败结算与 OpticalCamouflageAI 的受击回调。没有旁人察觉不能证明该次攻击被判为静默成功。

修改文件及具体内容：

- `CSharp/Shared/AI/InvisibleKiller.Melee.cs`
  - BeforeMeleeUse：冷却 reloadTimer>0 或要求瞄准却没瞄准时不创建临时 Shot/List。
  - BeforeMeleeImpact：已存在、同一使用者、已经 Finished 的挥刀记录遇到残留碰撞时直接返回；不自动制造攻击尸体的新记录。真正新挥刀仍由 Use 建立；无记录/换使用者时保留直接组件发起的捕获后备路径。
  - 新 HiddenFromVictim：同一近战碰撞的伤害判定复用 MeleeScope.Eligible，避免 HandleImpact 开头与 ApplyAttack 中间重复 Known 查询得到不同答案。
- `CSharp/Shared/AI/InvisibleKiller.cs`
  - BeforeHit 使用 HiddenFromVictim。
  - Finish(quiet=true) 再次 Mute 武器原声光范围。
- `CSharp/Shared/Equipment/Armor/OpticalCamouflage.cs`
  - Damaged 增加 __runOriginal，只有 Authority 且原攻击实际执行时受击破隐。
- `CSharp/Shared/AI/LastSeenSearch.cs`
  - 每次 Think 用 HashSet<Character> 收集 snapshot 中的目标，替代每个 contact 做 snapshot.Any，减少重复线性遍历/闭包。
- 新研究报告（仓库外）：`../Docs/AIC_潜行代码审阅_2026-11-08.md`。

**不要将这些修正描述为已实测解决偶发破隐。尚无游戏内结果；根因未最终确认。** 未添加击杀后免破隐宽限，也未屏蔽真实外部伤害。

审阅发现、未全盘改写：

- 额外光学观察每观察者 0.1s；烟雾目标全局 0.1s；最后目击 0.15s；异常物品/尸体 0.4s；察觉网络同步 0.1s、最多64项/客户端。
- Discover 有多个调用入口，同一时间重复调用不会重复加时间进度，但会重复背包听力遍历/视线计算；未添加可能破坏攻击声光消除时序的粗缓存。
- Unobstructed 主动删除原版 visibilityCache，可能增加射线；LastSeenSearch 又对每目标遍历观察者。
- CautiousInvestigation 周期全局扫 Item.ItemList 与尸体；规模大需实测再做注册表/空间索引。
- Concealment 每角色只有一个 source，未来多来源（掩体/模块）会覆盖，应设计组合。
- Shot.Success 是整次攻击共享 bool，多弹丸/多目标一处击倒即可影响整次静默；若要存活受害者报警需逐目标结算。
- 没有测量 FPS 或真实帧耗时，不要给出性能改善百分比。

### C. 声音与视觉独立叠加（最新代码变更，已完成）

同一 `OpticalCamouflage.cs` Discover 约第222行：

```csharp
float normalRate = 1f / Math.Max(0.1f, source?.RecognitionTime ?? 3f);
float closeRate = 1f / Math.Max(0.1f, source?.CloseRecognitionTime ?? 0.75f);
float visualRate = visible ? (distance <= inner ? closeRate : normalRate) : 0;
float soundRate = heard > 0 ? (heard > 1 ? closeRate : normalRate) : 0;
float progressRate = visible || heard > 0
    ? (visualRate + soundRate) * alertSpeed
    : now < state.NoiseHoldUntil ? 0 : -0.5f;
state.Progress = Math.Clamp(state.Progress + elapsed * progressRate / AwarenessCapacity, 0, 1);
```

- AwarenessCapacity 保持 2；远近各自判断后相加；多个携带物仍合成一个听觉线索，不按物品重复累计。
- 没有声视时才衰减，开门 NoiseHoldUntil 仍生效。
- 普通无警戒、条件持续、从零起算：单项远距6s，双项远距3s，单项近距1.5s，双项近距0.75s；警戒/戒备系数继续乘。
- 同步更新审阅报告原来“取较强档”的段落，已改为新的相加规则。
- 用户武器技能/视距浮动问题：已答可行；建议技能影响识破速度、观察者视距影响距离且加上下限；如随机差异应对 observer-target 固定抽样，不能每帧重随机。**目前没有实施授权数值，不能自动写入。**

### D. 两份 1.15 资料复核（最新研究，已完成）

输入已全文读取：

- `D:\BaiduNetdiskDownload\LuaCs_API_中文参考.md`（18907字节）。
- `D:\BaiduNetdiskDownload\Baro_1.15_新增清单.md`（10373字节）。

新增报告：`../Docs/AIC_1.15新增能力复核_2026-11-08.md`。该任务只研究，没有修改功能代码。

通过本地 Barotrauma.dll Mono.Cecil 与反编译确认：

- SelectiveColliderComponent：独立运动学碰撞体，需组件内 Body；按物种、物品tag放行；ColliderEnabled 可控；损坏/未附着禁用；可标记最近路径点阻挡。**默认 DisableColliderIfNotAttached=true**，无 Holdable/未挂墙则关；未来肉瘤/可站立物品要明确设false。不自动提供视线遮挡、潜行掩体、单向射弹、伤害护盾；HumanJumpClimb 需另扩展 Item 支撑。BlockClosestWayPoint 分支使用 item.Submarine，无潜艇归属时谨慎；ClosestWayPointDistance 注释写squared但实际比较 distanceSquared<value*value，为普通距离。
- TurretAmmo：炮塔下一发弹药的 reload/charge/power、放电距离/时长、颜色、粒子/灯光、Line、HitStatusEffect。DischargeElectricityScale、主分支方差可配置。**作用炮塔/驱动组件，不会自动修改 Projectile 粒子**；AIC脉冲电弧弹已有 focused particle 和显式缩放，不应直接替换。
- SwappableProsthetic：义体中内置物品切换，CurrentMode/ForceMode/DrawActiveItem，处理手槽。以后机械手工具/武器可用，普通义体免流血/EMP逻辑仍是 VelesProsthetic。
- 原生 Barotrauma.Plugins：IItemComponentRegistrar、IAIObjectiveRegistrar.RegisterObjectiveFactory、IStatusEffectService.RegisterAction、ExtraFields 等存在；未来小队/观察员订单可利用。ExtraFields 的 Set/Get/TryGet 不代表自动持久化/联网。
- IRepairToolDamageable.OnDamageRepairTool 存在，适用于自定义实体焊枪/切割器响应，不等于 Repairable UI 或射弹伤害。
- AIC ModConfig 已 Client/Server IsScript+UseInternalAccessName，LuaSetup加载现有脚本。
- VelesProsthetic 已四原版义体槽；AICCloneChamber.Persistence 先恢复截肢再装义体。
- 搜索 AIC C#/Lua 未发现 Reactor、ReactorBase、清单旧任务类型名直接引用；不是全量XML/依赖兼容保证。
- 本地 LuaCs 仍提供 IAssemblyPlugin、Compatibility.ILuaCsHook、Compatibility.ILuaCsNetworking。Lua参考是速查而非新旧差异，“全部45个Hook”不保证完整，动态hook/服务端客户端重载仍需查本地实现。
- Affliction 类名没增加不说明逻辑不变；清单无法覆盖现有方法内部、私有IL、网络、渲染、Content数据等变化。

推荐未来顺序：选择性碰撞体占位实验 → 新炮塔弹种评估TurretAmmo → 小队AI订单工厂 → 有需求再做义体工具切换。仅建议，未实现。

## Commands And Checks Run

### 编译与补丁检查

- `python "$env:TEMP/aic_validate.py"`：最新声视叠加变更后 **CLIENT success True errors 0 / SERVER success True errors 0**。
- `python "$env:TEMP/aic_stealth_review_probe.py" CLIENT Barotrauma.dll`：全源编译0错误，真实 Harmony 安装 MeleeWeapon.HandleImpact 与 Character.ApplyAttack（含受击破隐签名）成功。
- 同 probe 的 `SERVER DedicatedServer.dll`：同样成功。
- probe 在声视叠加改动前执行，随后只做了算法局部更改，已再双端编译；不必无变化重复测试。
- **没有启动游戏测试、没有实测破隐复现、没有性能基准。**

### 失败与恢复记录

- 首次 aic_validate.py 报 `ImportError: cannot import name load from pythonnet`，因为 TEMP 下 aic-runtime-tools/pythonnet 的包文件缺失。
- 只在临时工具目录执行 `python -m pip install --target "$env:TEMP/aic-runtime-tools" --upgrade pythonnet` 恢复 pythonnet3.2.1、clr_loader0.3.1、cffi2.1.1 等，**没有改项目依赖或全局包**。
- 首版 probe 不能 Python import 内部 MeleeWeapon，改用 Character 所在程序集反射 GetType 获取类型，之后双端挂钩成功。
- 若干 rg 使用 Windows通配文件路径或错误cwd曾失败，已改正确目录/路径；不代表项目错误。
- git diff --stat 有 LF→CRLF 提示，未做全盘换行格式化。

### 临时工具与检查产物

这些在 `%TEMP%`，可能被清理；下一线程先验证存在：

- `aic_validate.py`：全 CSharp/Shared、游戏+插件引用，CLIENT/SERVER分别编译。用 Roslyn 的 InternalsAwareAssembly / MetadataImportOptions.All / TopLevelBinderFlags=37748738。不部署DLL，不启动游戏。
- `aic_stealth_review_probe.py`：以CLIENT/SERVER参数运行，内存编译再安装/卸载两组Harmony；不进游戏。
- `aic_movement_noise_probe.py`：较早确认 Character.UpdateSoundRange Noise getter替换实际安装成功的工具。
- `aic_repair_gui.py`：其 `a=AssemblyDefinition` 之前是 Pythonnet、Roslyn、Cecil 初始化，可复用做临时检查。
- `aic_115_review.py`、`aic_luacs_reference_check.py`：最新本地版本/API检查脚本。
- `aic_115_SelectiveColliderComponent.cs`、`aic_115_TurretAmmo.cs`、`aic_115_SwappableProsthetic.cs`、`aic_115_ReactorBase.cs`、`aic_115_IRepairToolDamageable.cs`、几个插件接口等：本地反编译副本。
- `aic_melee_stealth_native.txt`、`aic_melee_damage_path.txt`：较早原版近战 IL。MeleeWeapon.Use 原版即使开始挥刀也返回false，现有捕获靠 Hitting/User，别改回只看返回值。

## Current State / Do Not Touch

- 最新功能代码修改是声视相加，双端编译通过；两份资料研究也已完成。交接时无正在运行的测试或安装任务。
- 本轮最近改过的4个功能文件：InvisibleKiller.cs、InvisibleKiller.Melee.cs、LastSeenSearch.cs、OpticalCamouflage.cs。它们原本就是未跟踪功能文件，不会出现在普通 git diff --stat 中。
- 新增的2份报告在仓库外 Docs；本 AGENT_HANDOFF.md 在仓库根内。
- 工作区其余大量功能来自较早对话，尤其 HumanJumpClimb、ActiveCrawl、LowPostureCollider、MechanicalLanding、BurnExtinguishing、机器人断肢与义体、屏障、烟雾、天赋、中文英文文本、filelist、各势力护甲XML等。不要重置/清理。
- `Sounds/Jetpack/End.wav`、`Loop.wav`、`Start.wav` 已是删除状态，原因不属于本轮，**不要擅自恢复或再删除别的资源**。
- 典型未跟踪：AwarenessMeter、CautiousInvestigation三个文件、Concealment、InvisibleKiller两个文件、LastSeenSearch、SmokeRetaliation、OpticalCamouflage三个文件、BarrierGenerator、ArmorMovement、MechanicalSevering、MovementNoise、VelesProsthetic、TsunamiScope、SmokeObscurant、烟雾/屏障/义体XML贴图、两天赋图标等。提交时必须在用户授权后整体审视，不能仅 git add 当前几个文件。
- 本次未提交、未推送、未创建线程。保存交接后停止，等用户切换。

## Remaining Issues / Open Decisions

1. **近战秒杀破隐是否修好：Unknown**。需游戏复测，不能根据成功编译宣布解决。
2. 如果复现，应临时记录到底是攻击失败 Finish(false)、受击 Damaged、斗篷被卸下/损坏或其它状态造成 Fade下降，并记录 Shot.Hidden/Talent/Success、碰撞资格、挥刀生命周期。避免直接加免破隐时间掩盖问题。
3. 声视相加的游戏内速度和平衡尚未实测；总容量保持2，属于用户明确要求。
4. 武器技能增强潜行和按观察者视距浮动只有可行性讨论，范围/公式/上下限 **Unknown**。用户给数值或继续要求后再实施。
5. 多来源隐匿、声音候选缓存、视线查询缓存、异常物品空间索引是后续选项，未授权全面重构，也未测出具体帧瓶颈。
6. 选择性碰撞体、TurretAmmo、义体内置工具、原生AI订单等只是技术储备，不是自动排期的新需求。

## Next Steps

1. 用户切换后，先读本文件并运行轻量 git status，确认版本与未提交改动未被其它线程改变。
2. 等用户说明下一项；若继续潜行，优先确认超聚变之刃单刀秒杀的游戏内复测结果。
3. 若仍破隐，追踪准确 Reveal/斗篷失效入口，在同一攻击作用域内修复，保留真正受伤与攻击失败破隐。
4. 若要落实技能/视距模型，先确认“武器等级”是否指人物 weapons 技能，以及最小/最大影响数值；抽样变化按observer-target稳定存储，别每帧随机。
5. 如用户选择新版本功能实验，先单独做 SelectiveColliderComponent 占位验证：人物碰撞、站立、射弹、视线、AI路径、攀边逐项区分。
6. 有源码修改再运行合适的双端编译；只有新挂钩或签名改变才重复原生Harmony安装检查。实际游戏行为仍需实测。
