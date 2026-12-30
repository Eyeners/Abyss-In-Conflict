# AIC 项目交接与系统索引

## 项目位置与协作约定

- Mod 根目录：`D:\steam\steamapps\common\Barotrauma\LocalMods\Abyss In Conflict`。
- Mod 代码、XML、Lua、贴图和站点模块都在本目录。D:\steam\steamapps\common\Barotrauma\LocalMods\Docs 是共享研究、设计和工具目录，编辑前先确认需求指向哪边。
- 本目录可能同时包含多轮对话留下的未提交改动和新文件。开始工作先读用户规则、检查 Git 状态和实际代码，保留已有内容，不用 reset 或批量清理来“整理”工作区。
- 继续一项已授权工作直到交付并核对相关入口。只有重大范围变化、确实无法推进、必须由用户作重大选择或即将进行不可逆操作时才停下来。
- C# 改动优先复用现有类、Harmony 接口、DLC 库存和已有网络模式。界面/游戏行为改动需区分编译验证与游戏内验证。没有要求时不额外新增测试。
- 编译脚本在 `..\Docs\Tools\aic_compile_unstable.py` 和 `aic_compile_stable.py`。按修改范围运行 CLIENT、SERVER 或双端编译。脚本编译源码，不等于游戏内验证。

## 系统概览

### 战役、舰队与战斗

核心位于 `CSharp/Shared/Campaign/`。`RelayCampaign` 在 LuaCs 插件生命周期内安装战役 Harmony 补丁，随后启动 `FleetCampaign`。舰队主状态存于按 `Map` 索引的 registry，并通过 `FleetRecord` 表示舰只、货物、损伤、订单和火炮配置。

- `FleetCampaign.cs`：状态、世界步/轮次推进、存档加载和插件安装入口。
- `FleetRecord.cs`：舰队保存格式与战舰状态字段。货物、命令和损伤序列化在同一记录中。
- `FleetOrders.cs`、`FleetVoyages.cs`：命令可用性、寻路、航行、维修、工作和每轮推进。
- 站点任务指令通过 FleetCampaign.StationJobAvailability 的同一套条件预览和派工（实现位于 FleetOrders.cs 的 FleetCampaign 分部）。DLC 自动选中的 nestmission_playeroutpost、miningmission_playeroutpost 可由明确下令的舰船接手。每项到站工作 2 班，保留玩家已达成目标的任务，防止舰队重复认领。舰队已结算的本巡回任务保留原版会话序号，在 Mission.End 前跳过重复结算。
- `FleetHeadquarters.cs`、`FleetHeadquartersUI*.cs`：指挥中心访问门槛、舰队命令、制造、配置、合同、地图呈现。
- `FleetCombat.cs`：无玩家在场时的舰艇对战结算。主要火炮按武器型号定义命中率、弹数、单发伤害、结构遮挡和装填节奏；`FleetDamage` 的结构、电气、机械、推进健康影响战斗命中、输出、速度和逃脱。
- `FleetArmament.cs`、`FleetModels.cs`：舰体武器槽、装备选择、可建造舰型和报价。
- `NativeFleetDamage*.cs`：把原版遭遇任务的敌舰接入抽象损伤、战斗拦截、援修和沉船。
- `FleetNetwork.cs`：客户端刷新请求、服务端舰队快照。状态以地图 Seed 绑定，并分包传输序列化 XML。

关键命令入口：

- 指挥 UI 通过 `FleetHeadquarters.Send(...)` 发动作。服务端 `Execute(...)` 再调用 `FleetCampaign.TryOrder(...)`、`TrySetMode(...)`、`OrderHull(...)` 或 `FleetArmament.Refit(...)`。
- `FleetCampaign.CanOrder(...)` 是 UI 可用性和服务端执行共用的主要校验。为新订单加 UI 前先检查这里及 `OrderDestination`、`DirectedShift`。
- `FleetOrder.Intercept` 用 `NativeFleetDamage.TargetId/TargetRaid` 识别敌方原版任务；路线在 `FleetVoyages.Routes` 计算，交战在 `NativeFleetDamage.InterceptAt/Crossings` 汇入 `FleetCampaign.FightRaid`。
- `FleetOrder.Assist` 仅在目标损伤存在且协助者带有可用维修材料时允许。自有舰、原版任务舰各有单独状态分支，记得保持两边一致。
- `FleetHeadquarters.Accessible(port)` 要求当前自有站点中存在舰队指挥室模块。舰队指挥功能不属于普通站点管理 UI。
- 行商和自由舰每航行轮次产生 50 Mk 运行费用，欠费累计在 `FleetRecord.OperatingArrears`。燃料核算没有由该逻辑更改。

### 中继站与站点工作

- `RelayCampaign.cs`：中继站记录、调度、施工班次、站点所有权和世界步推进。
- `RelayUI*.cs`、`RelayMap.cs`、`RelayNetwork.cs`：客户端中继站图表/UI和服务端派遣、升级、快照接口。
- `RelayDispatch.cs`：派遣居民、材料、食物、燃料与站点公款的实际结算。
- `RelayTraffic.cs`、`RelayUpgrades.cs`：航道加速、过路费、升级效果。
- 2026-12-12 武装岗哨对敌方航行任务按基础航速 ×0.5 结算，其他通行舰船保留原倍率。使用 `RelayTraffic.SpeedAt/ConsumeShift/LegShifts` 统一预测、实际推进与迎击时间。原版任务用整数计时，`NativeFleetDamage` 在 `aicRaidDamage/halfstep` 保存各任务的半步余量，旧档默认为零。
- `RelayWildlife.cs`：中继站沿线生态与生物相关处理。
- `JanitorStation.cs`、`JanitorBags.cs`：有清洁工在岗时按班次清理本站舱室内的尸体，对话还会收拾地上的行李袋。由内到外入库，只有佩戴在 Card 槽的 ID 卡随尸体移除。未能入库的物品和承载它们的容器或尸体留在原处。
- `StockkeeperStation.cs`、`StockkeeperLossPrevention.cs`：仓库管理员工作站、仓库访问和减少站点财富损失类随机事件。
- `GdfTechnologyUnlocks.cs`：GDF 站点模块科技解锁显示。

新增 DLC 站点模块时，先检查 `RelayCampaign.Owns/AvailableWork`、`RelayDispatch.TryDispatch`、模块 XML 和 `filelist.xml`。资源扣除应复用 `FleetCrates`，避免只查站点场景中已加载的实体箱子。

### 虚拟仓库与货箱

- `FleetCrates.cs` 定义商品目录和箱内单位；普通贸易箱为 10 件，手持散装弹药为角色背包的 10 组一箱，允许领取不足一箱的余件。箱内数量上限由 ManifestCapacity 决定，联机数量用 UInt16，资源单位换算仍用 BoxSize。建筑材料保持单件/单箱单位。
- `FleetCrates.Outposts.cs` 把 DLC 的站点物资账本与当前站点实体同步。货箱清单写入 DLC 资源状态并保存序列化物件状态，库存可以离开当前站点后继续存在。
- `FleetCrates.Warehouse.cs` 提供 `FungibleWarehouseStock`、`ChangeWarehouseStock` 等统一虚拟库存接口。
- `FleetCrates.StoredPieces.cs` 提供 `WarehouseStock`、`SavedPieces`、`TakeWarehousePieces`、`StoreWarehousePieces`。需要扣除库存时，优先使用 `TakeWarehousePieces` 的提交回调，让支付/实体移除和仓库扣料共同成功。
- `FleetWarehouse.cs`、`FleetWarehouse.Network.cs`、`FleetWarehouseUI*.cs`：站点仓库对话、身上/潜艇/仓库来源切换、箱子存入/取出和客户端同步。通过仓库管理员对话打开。存入不检查 StolenDuringRound，保留访问、非空容器、连接及装备检查。领取时逐件快照优先，取一件、取一组和整箱拆开均按实际交付数扣减。
- `FleetWarehouse.Fabrication*.cs`：站点虚拟货物对站内工作站/合成台的输入支持，尽量沿用原版柜子链接和输入检查方式。
- `DeviceCatalogWarehouse*.cs`：DLC 手持设备目录读取虚拟仓库物品；`OutpostModuleWarehouse.cs`：DLC 站点模块建造所需物资。
- 舰船制造和中继站派遣也使用虚拟及场景建筑材料。检查这些路径时，确保虚拟库存与实体箱不会双计数，保存有状态的物品时也不要丢品质/耐久。
- `FleetWarehouse.OverviewStock` 是客户端浏览用的缓存快照，服务器执行交易必须从 `FleetCrates.WarehouseStock` 读取实时状态。

其他使用仓库的入口：NPC 拾取与工作需求在 `FleetWarehouse.NpcPickup.cs`，生产和农业入库在 `FleetCrates.Harvest.cs` / `FleetCrates.Outposts.cs`，站点采购结算在 `FleetTradeSettlement.cs`，损耗和未归档物资在 `FleetCrates.StartingStock.cs`。

### 批发交易、市场与损伤

- `FleetMarkets*.cs`：站点/DLC 商品市场、盈余和短缺报价、折扣、初始行商货物、补给、利润转账和采购选择。
- `FleetTradeWindow*.cs`、`FleetTradeSettlement.cs`、`FleetTradeDelivery.cs`：原版交易 UI 的购买/出售/潜艇送货、站点仓库结算及玩家小额交易。
- `FleetBulkLot` 位于 `FleetRecord.cs`，把一批 DLC 市场资源份额表示为货舱中的大宗批次。金额使用 DLC 资源账本的单位，避免加载所有物品实体。
- `FleetDamage.cs` 是舰艇抽象健康状态；`FleetCombat.cs` 把原版遭遇或舰队之间的交战转化为武器轮次和系统损伤。
- `MiningSurplus.cs` 修正 `surplusmining` 条件检查，使矿业盈余效果按指定科研物资条件触发，并作用于原矿报价。
- `FleetPiracy.cs`、`FleetWrecks*.cs`、`FleetEncounter*.cs`、`FleetCommand.Defense.cs`：海盗袭击、战斗遭遇、沉船打捞与站点防御。

更改交易或货物数量时，核对一箱容量、原版 DLC ItemRatio、实体物资同步、玩家零售购买和站点财富的马克/财富单位换算。

## 已实现功能与当前状态

- 2026-12-13 站点委托。指挥台右键已揭雾站点打开 `FleetHeadquartersUI.Postings.cs`。自有站点支持按任务派一艘船或下达连续派工，居民站内巢穴读 DLC 的 `nestdanger`。外站每 4 班按实际需求评估巡逻、修信标、补缺运输。报价和履约分别在 `FleetPostings.cs`、`FleetDispatch.cs`，结算在 `FleetMarkets.Contracts.cs`。保存报价、在途货批与预留款时同时核对 `FleetCampaign.cs`、`FleetRecord.cs`、`StationOffer.cs`。舰船实际推进后才扣雇期。需实机复核联机抢单和海图显示。
- 共享设计稿在 `..\Docs\AIC_进阶战役设想.md`，相关页面在 `..\Docs\visuals\`。附录区分 DynamicEuropa 两个本机版本的海盗港和巢穴配置。分段护航、海盗据点重建、陆战队与天灾仍属规划。

- 舰队指挥中心包含舰队指挥、舰艇制造、舰队配置、雇佣合同分页；舰队由玩家站点制造，按站点船坞计算费用和工期。每艘舰有型号、火炮槽、弹药/武器配置和抽象损伤。
- 玩家自由舰支持自由、探索、命令模式。地图显示当前发现海域并复用原版地图迷雾。左键选择自有舰，右键目标打开上下文命令；路径按地图航道显示，取消选中后隐藏。
- 可对敌方遭遇任务下达迎击/拦截，对友军损伤舰只协助维修，对损坏中继航道执行修复，对沉船打捞。上下文菜单应按目标状态隐藏无效维修选项。
- 2026-12-12 航道复核：`FleetWrecks.PlaceWrecks` 挂在 `Level.CreateBeaconStation` 后。生成固定沉船时临时把中继站纳入原版间距检查，结束即移出，不改变站点类型。地形放不下的沉船不消耗生成物资，保留记录，常规侵蚀仍有效。需实机复核冷洞狭窄航道。
- 2026-12-12 `BeginNativeStep` 和 `LastNativeStep` 防止敌舰在同一次原版站点遍历中换段后再次推进。`FaceTarget` 对同航道或接在出发端的相邻航道按当前位置调头。原版同类任务未生成实体的分支，仍可被场外舰艇迎击。中继站通常在航段中点抽取两次系统损伤，换段时补漏，结构不强制优先。地图战损提示、迎击目标和控制台用短编号关联，控制台可核对实际生成设备和耐久恢复。
- 2026-12-12 迎击和战损：`RelayCampaign.OnLoadCompleted` 注册 `NativeFleetDamage.Install`。原版任务用 `Location.AddMission` 继承同一目标 ID、船型和战损，航道中点受击标志逐段重置。`StartMissionSpecific` 完成后向实体艇投射已有战损。迎击按实时班次和原版结算补步计算，相遇时才交战。真实遭遇交给现场处理。旧档无法匹配的迎击指令在开局解除，保留当前航段，不自动改追同类目标。
- 2026-12-12 地图与船坞：舰艇按实际出发端定向，轻微受损也显示齿轮，悬停列出系统完好度和己方最近战报。分类块用独立底框、点击层和文字，空点应用原版 Off 样式后显式设置白色。预览和战斗共用 `FleetCombat.FromShip` 读取升级。双端编译、离线交会与同航道多艇存读档检查通过，实际图形、实体受损及多人同步待实机验证。
- 2026-12-12 `FleetHeadquartersUI.CommandDetails` 单独展示航行、指令和运营数据。改装左侧四个独立分类块使用原版 UpgradeIndicator，每个点对应一个项目，依次为空、部分升级、满级。项目列表复用 UpgradePrefab 图标、GUIProgressBar 和 UpgradeBuyButton。价格、购买校验与实际效果仍由 AIC 处理。
- 2026-12-12 地图补回：`FleetMap.Install/Dispose` 必须安装和关闭 `FleetHeadquartersUI`。指挥台独立相机以地图坐标限制中心，原版地图保留原有缩放和地球仪。派遣、雇佣、迎击和行商区域统一用 `FleetCampaign.VisibleOnMap/VisibleRoute`，不要求亲自经过。航段任一端可见即显示。CLIENT 读取原版迷雾，SERVER 按原版 512 格和访问、勘探记录还原。自定义地图格尺寸需另行核对。原有雇佣海域和任务资格仍保留。
- 2026-12-12 指挥台排查：已知目标允许经未探索航段中转，不自动开图。探索模式仍在首个未知节点停下。右键预检与服务端共用 `FleetCampaign.OrderError`，橙色命令可悬停查看原因并提交复核。迎击下令时绑定任务航段 GUID，兼容旧目标串。左键切换己方舰，右键忽略本舰图标。需实机复核旧档自由舰返航、迎击存读档与联机同步。
- 最近修正了指挥地图右键目标命中、敌舰拦截路径及抵达后的战斗结算、协助维修损坏门槛、缩放地图平移边界，以及舰队指挥下拉列表视口适配。
- DLC 建筑模块、舰艇制造和中继站派遣可以消耗站点虚拟仓库中的建筑材料。客户端报价读仓库快照，服务端交易从权威库存扣除。
- 舰队模拟在 FleetCombat.cs 结算。萨里沙切割激光每轮必中一次，基础 20，优先对结构造成双倍伤害，溢出按普通倍率。脉冲激光每次命中额外独立判定 15% 减员，与系统恶化概率合并，每艇每轮合计最多损失一岗。
- FleetCommand.Defense.cs 的 FightRaid 统一处理航道迎击、站点防守和海盗遭遇。仅敌艇本次被判摧毁时，存活、未撤离、未瘫痪且有空位的非商船共享回收机会。钢条 70% 出 1～2 箱，T2 钛铝合金 40%、T3 及以上刚素棒 30% 各额外判定 1 箱，高阶材料先装。BoxedCargo 存实际件数，battle 下的 salvage 仅记录最近战报箱数。
- NativeFleetDamage.Crew.cs 在原版相关遭遇任务的 InitCrew 前按 CrewLossMask 调整生成名单，结束时恢复模板。战损图标提示模拟减员。四个岗位与实体 NPC 总数不一定相同，AIC 舰队由 FleetPersonnel.cs 跟踪实体阵亡。
- GDF 舰队指挥台、陆战队管理台、传送门、GDF 气闸及相关站点模块文件在 `Items/ShipItems/` 和 `卫戍者/站点/`。气闸的电路结构和视觉拼接以前需要实机核对，新增子文件不要随意删改模块中已有线缆。
- 清洁工和仓库管理员岗位、工作站和对话已加入模块体系。站点职业、模块成本和出现条件分别检查 `Jobs/`、`Events/`、`卫戍者/站点/GDF_BuildableModules.xml`。
- 货箱、站点仓库、农业/采集者入库、工作站识别、NPC 拿取虚拟物品属于多个接入点，不要只改仓库 UI 而遗漏 DLC 账本或服务器扣除逻辑。

## 网络与安全边界

- 战役状态通常由服务器权威维护，客户端发送请求，服务器校验权限后修改状态并回传快照。新增请求时验证地图 Seed、参数长度、玩家权限、当前站点和资源状态。
- `FleetNetwork` 和 `RelayNetwork` 是不同状态域，各自有协议版本。更改序列化字段时维持旧存档默认值，并考虑客户端/服务器同时升级。
- 站点虚拟仓库操作要验证自有站点、当前停靠位置、交互范围和战役权限。客户端展示数量不作为扣除依据。
- 状态物品通过保存的 XML 片段还原时，尽可能保留 item prefab、condition、quality、耐久和子容器；不要把全局装备扫描误认为背包中可出售物品。

## 其他已实现系统索引

下面是当前源码功能分区，细节以实现文件和 `..\Docs\README.md` 索引中的专项文档为准。这里记录入口和依赖关系，不把历史对话按日期逐条罗列。

- **战术 AI 与小队**：`CSharp/Shared/AI/` 含沙包掩体、射击/压制、尸体和枪声调查、警戒计量、玩家盾兵小队、巡逻与医疗行为。`TacticalCover*.cs`、`ShieldFormation*.cs`、`CautiousInvestigation*.cs`、`ProjectileSuppression.cs` 是主要入口。队友导航沿用原生订单和 AI objective，覆盖/射击由 Harmony 接入原版目标更新，不要直接重写原版全套 AI。
- **潜行和站点犯罪**：`OpticalCamouflage*.cs`、`InvisibleKiller*.cs`、`AnonymousIdentity.cs`、`StationCrime*.cs`、`LastSeenSearch.cs`、`SmokeRetaliation.cs`。视觉与声音察觉分别计算后合并进度；犯罪记录、匿名身份和警戒搜索彼此相连。新改动要区分真正受伤、攻击暴露、目击者发现和声音追踪，不能用统一宽限时间遮盖不同入口。
- **移动与物理**：`CSharp/Shared/Movement/` 包含钩索摆荡、磁吸/墙面行走、攀爬和楼梯、主动匍匐、低姿碰撞体、推进/喷气、动力滑索、时元冻结与机械义体。`SurfaceFrame.cs`、`MovementState.cs`、`CustomColliderStorage.cs` 提供共享运动坐标、状态和碰撞体保存入口。改人物运动时须核对原生 Character/AnimController 更新顺序、服务器同步、动态碰撞和跨帧状态恢复。
- **护甲和装备**：`CSharp/Shared/Equipment/Armor/` 含护盾、适应性抗性、穿甲、热成像、光学迷彩、焚风冲刺和闪避。护甲主体、贴图绘制、运动效果常拆为多个插件类。热成像入口在 `Equipment/Armor/ForesightGridThermal.cs`，通用绘制/查询工具在 `CSharp/Shared/Utilities/ThermalView.cs`，运行前先核对装备槽、更新频率和纹理缓存。
- **克隆系统**：`CSharp/Shared/Cloning/AICCloneChamber*.cs` 管克隆舱、AI、失效/损坏、污染、复用和出生恢复；`AICCloneTalentProgress.cs`、`RevengeProtocolSeverance.cs` 连接职业进度和死亡/克隆事件。角色库存恢复涉及切肢与义体安装顺序，新增恢复步骤要保持幂等。
- **武器和投射物**：`CSharp/Shared/Weapons/` 含激光、光能枪、声波/电磁武器、投射物轨迹、爆炸压力波、燃烧、近战、轨道打击和视觉特效。视觉特效通常与伤害/命中逻辑分开，先辨认任务是改原生射线/Projectile 还是仅改绘制。`Weapons/Utilities/` 集中有若干追踪、目标筛选和肢体扫掠工具。
- **GDF 站点和特殊关卡**：站点模块在 `卫戍者/站点/`，可建造定义集中 `GDF_BuildableModules.xml`，模块统一由 `filelist.xml` 注册。固定灯光、背景贴花、墙体、门和电路线各自有深度/遮挡属性。`Airlock.cs` 是自动消洗室逻辑入口。保存 `.sub` 前先分清运行电路、装饰线缆、墙体隐藏层和可交互实体。

### 通用插件与 XML 接口

- 多数独立 C# 功能实现 `IAssemblyPlugin`，在 `Initialize` 创建唯一 Harmony ID，在 `Dispose` 调用 `UnpatchSelf` 并释放静态资源。较大的战役功能由 `RelayCampaign` 统一安装与卸载；扩展这类功能时优先接它的 `Install(harmony)`，不要再创建第二套重复补丁生命周期。
- LuaCs 通过 `filelist.xml` 注册 C#、Jobs、RandomEvents、Item、OutpostModule 等资源。新建 XML 或贴图后检查是否已由父 XML 自动载入，避免重复注册；标识符用于跨文件接口，不能只改显示名。
- 船舰、站点、职业和随机事件功能通常分为 XML 内容定义与 C# 运行补丁两层。事件 XML 负责触发条件和对话动作，C# 负责当前状态检查、服务端权威操作及持久化。新交互应沿用现有对话 Action/网络入口，不从客户端直接修改存档状态。
- 多人逻辑由服务端校验并写入状态，客户端主要负责 UI、地图和物品展示。添加客户端绘制插件时用 `#if CLIENT` 隔离引用，避免专用服务器缺失图形类型。

## 待继续核对的重点

以下表示需要真实环境或继续工作确认，不代表已确认存在缺陷：

1. 游戏内实际验证最近的右键迎击敌舰、同海域追击、遭遇任务跳过/结算与多人同步；编译成功尚未覆盖游戏输入与任务生命周期。
2. 实测协助维修仅在受损敌我舰只上出现，且到达前被修好的目标会取消订单。舰队维修应检查工具/材料是否按损伤系统正确消耗。
3. 指挥地图高缩放边缘的横纵移动、右键菜单位置和不同屏幕尺寸下拉菜单的实际布局。
4. 实测 DLC 站点模块建造、舰艇制造和中继站派遣能识别虚拟建材；测试实体与虚拟建材混合扣除、材料不足和存档重载。
5. 对所有站点消费者继续按相同原则巡查：DLC 仓储模块、加工台/自定义合成台、手持设备目录、模块建造、站点购买、NPC 工作需求、工作站配方、农业产出和贸易结算。
6. GDF 气闸、工作台、清洁工/仓库管理员对话、尸袋清理和库存属性保存需在目标存档中实测。此前用户反映过货箱提取和站内工作台接入问题，确认目前源码对应的补丁是否已进入正在玩的游戏版本。
7. 2026-12-12 奥山存档 39 核查：bk2 地图世界步 4，联盟接管任务来源 29，剩余路径 52→88→124；世界步 9 的存档在奥山经济日志 Step 6 有两条同来源的 `economylog.mission.outposttakeover_reinforcements_coalition`，对应 DLC 接管任务失败动作。F8 改动 RoundDuration，原版过渡时结算，不能由存档反推按键次数。排查同类问题先比对地图世界步、AIC 舰队步、航段中继速度与站点经济日志。
8. 2026-12-12 指挥台 `SetChartRoute/DrawLastLeg` 使用地图标记实绘位置截断末段，不改模拟寻路。玩家站点图案原版底部开口，保持原样。焚风与时元背包残影共用 `CharacterSpriteParts`，绘制时按同一帧姿势采样并统一使用相机矩阵。待实机检查左右朝向冲刺、航道目标跟踪。

## 验证方式

- 编译命令：`python ..\Docs\Tools\aic_compile_unstable.py CLIENT` 和 `SERVER`。源码变化后重新运行，并区分编译结果与游戏内验证。
- 资源 XML、职业、站点模块和 `filelist.xml` 有改动时再检查引用路径、标识符和 XML 可解析性。
- 只有编译、静态检查结果时，要在交付中明确仍未做游戏内行为实测。
- `git diff --check` 可能因 `filelist.xml` 的 CRLF 行尾显示空格提示。不要因此格式化整个文件或项目。

## 重要文件入口

- `FleetArmament.cs` / `FleetUpgrades.cs` / `FleetHeadquartersUI.Refit.cs`：`Slots` 读取舰体武器挂点，`Options` 生成兼容装备与报价，`Refit` 在服务端校验靠港状态并完成更换。界面通过武器原版 `UpgradePreviewSprite` 与 `ItemPrefab.Description` 展示装备目录；槽位位置取自舰体布局。四类舰队升级为结构、电气、机械、推进，购买状态保存在 `FleetRecord`，机械升级同时影响模拟装填和战力预览。
- `FleetHeadquartersUI.Shipyard.cs` / `FleetCampaign.CancelCommission`：制造页取消未完成订单前弹出确认，退款和材料返还由服务端处理。旧订单缺少安全退款数据时不会被取消。
- 舰队改装页把结构、电气、推进和机械作为升级类别，各类别展开独立的三级项目；等级随 `FleetRecord` 序列化。武器目录锚定到艇体槽位，列表复用原版 `UpgradePreviewSprite` 与 `ItemPrefab.Description`，并显示模拟射击、价格和战力变化。
- `CSharp/Shared/Campaign/FleetCampaign.cs`：舰队系统安装与生命周期。
- `CSharp/Shared/Campaign/RelayCampaign.cs`：中继站系统入口与推进。
- `CSharp/Shared/Campaign/FleetCrates.cs` / `FleetCrates.Outposts.cs` / `FleetCrates.Warehouse.cs` / `FleetCrates.StoredPieces.cs`：货箱与虚拟库存的目录、同步、结算和状态保存。
- `CSharp/Shared/Campaign/FleetWarehouse.cs`：仓库会话和取存操作。
- `CSharp/Shared/Campaign/FleetHeadquarters.cs`：舰队指挥中心服务端请求和舰艇制造。
- `CSharp/Shared/Campaign/FleetOrders.cs` / `FleetVoyages.cs`：舰队订单、路线和航行逻辑。
- `CSharp/Shared/Campaign/FleetCombat.cs` / `FleetDamage.cs`：抽象舰战与系统损伤。
- `CSharp/Shared/Campaign/OutpostModuleWarehouse.cs` / `DeviceCatalogWarehouse.cs` / `FleetWarehouse.Fabrication.cs`：DLC 建造、设备目录和工作站接入。
- `卫戍者/站点/GDF_BuildableModules.xml`、`filelist.xml`：GDF 可建造模块和内容注册。
- `..\Docs\Tools\aic_compile_unstable.py`：当前不稳定版编译脚本。
