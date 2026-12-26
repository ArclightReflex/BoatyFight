# BoatyFight 设计决策基线（M0）

> 架构裁决依据：[review_result_astra63.md](<C:/Pack/SandboxFlood/docs/review_result_astra63.md>)

## 1. 项目与目标
- **名称 / ident**：`BoatyFight` / `boatyfight`
- **s&box 工程**：`C:\Pack\SandboxFlood\boatyfight\boatyfight.sbproj`（`game.minimal` 模板，引擎 `26.12.18`）
- **服务器目标**：4 vCPU + 8 GB RAM 承载 **16 名玩家 / 16 艘活跃船**
  - `TickRate = 30 Hz`（`dt = 1/30 s`）
  - 姿态快照 `15 Hz`；水位绝对帧 `2 Hz` 错峰（`880 B/船`）
  - 体素 CA `10 Hz`（`slot % 3` 轮转，**6 / 5 / 5 艘/tick**）
  - 单船固定 `24 × 12 × 6 = 1728` 地址，上限 `800` 实体占格，`≤ 64` 粗碰撞盒
  - 全场动态残骸 `≤ 16`（TTL 4 s），炮弹池 `64`，宏观水包池 `128`

## 2. 武器与工具定案（2026-12-26 新增拍板）

### A. 手持水炮（唯一主动机动工具 + 无限弹药常规武器）
- **双重职责**：既是“海上冰壶”唯一主动推进/转向工具（无主动引擎/方向盘），也是无限弹药常规武器。
- **操作**：按住鼠标蓄力，**蓄力时长决定发射力度与射程**。
  - 短按/低蓄力（≥ 20% 门槛）：允许分段点喷微调船姿。
  - 正常蓄力：发射高压水团/水柱，对支撑船在世界脚点施加 `-0.95J`、角色 `-0.05J`；命中异船施 `+J` 与少量灌水/击退；命中**同物理根**全额抵消整对冲量与力偶（不产生推力、不回充）。
- **过充炸膛（低惩罚反馈）**：按住超过 `MaxChargeSeconds` 触发炸膛：
  - **0 生命伤害**，不击杀玩家。
  - 在玩家当前位置/站立格直接制造一定水量（写入 `WaterLedger.SpillBurst`），既制造喜剧失误与“低阻力失控/积水微增”的轻惩罚，又自然接入抽水循环。
- **充能来源**：抽海水极慢（~10–12 s 满罐，支持中断续充），抽自家舱内积水稍快；手持水炮常规射击也消耗罐水或遵循慢速回压规则（待 M1 实机手感调优）。

### B. 船载固定炮（高重力盲射重武器）
- **搬运装填玩法**：炮弹是**体积较大的实体道具**，必须从船上存放点/弹药架**搬运到炮口装填**才能发射；**炮弹的摆放位置直接构成玩法**（堆在高处抬高重心、堆在露天甲板易被炸飞/浪扫、放在深舱安全但装填路远）。
- **盲射弹道**：高重力影响范围的抛物线盲射（无自动落点准星，玩家需手动调整炮口俯仰/偏航，配合落水高水柱校射）。
- **回报**：单发**威力巨大**（强破甲/大面积开洞 + 猛烈造浪与越浪水球 + 显著后坐力力矩）。

## 3. 权威与同步契约（冻结）
- Host/Server 独占全部刚体、角色运动学胶囊、命中与水位账本；`OwnerTransfer.Fixed`、`NetworkFlags.NoTransformSync`、关键同步属性用 `SyncFlags.FromHost`。
- 角色站在船上采用甲板相对锚定 `support = (ShipKey, cell, topologyRev, localFoot, relVel)`；跳离只继承一次点速度；离地 3 tick 禁吸附。
- 水位同步只发 `880 B` 独立绝对帧（16 B 头 + 864 B 4-bit 量化 `w ∈ [0, 1.5]`），丢包下帧自愈，客户端仅做 `0.2 s` 视觉过渡。
- 物理与模拟核心置于纯 C# 目录 `boatyfight/Code/Sim/`（无 `Sandbox` 引用），由 `sim/BoatyFight.Sim.Tests` 直接编译引用跑单元测试与 16 船 Benchmark。

## 4. M0 验收清单
1. 纯 C# `BoatyFight.Sim` 零引擎依赖编译通过，独立测试与 Benchmark 可运行。
2. CA 密闭随机倾斜 `10^5` 步及干格/满格/破口/抽排/炸膛并发双精度质量守恒误差 `≤ 1e-6`，无 NaN/负水量。
3. 箱船排水/开孔/抽干三条曲线闭合，符合“额外水重模型”（不重复扣浮力）。
4. 水位帧 `880 B` 往返编解码误差 `≤ 0.05` 格当量。
5. 16 船满格（1728 地址）30 Hz 调度 Benchmark：预热后 **0 B/tick 托管分配**，记录单核每 tick 耗时与 p95/p99。
6. s&box 侧 M0 探针代码就绪：`ApplyImpulseAt` 双 `Vector3` 参数顺序/单位实测探针、双船刚体桥接组件、`boatyfight.sbproj` TickRate 调为 `30`。

## 5. s&box 26.12.18 实机探针结果（2026-12-26）
- `local.boatyfight` 与 `local.boatyfight.editor` 在 s&box `26.12.18` 中 **0 错误 / 0 警告** 编译通过。
- `PhysicsBody.ApplyImpulseAt(Vector3 position, Vector3 velocity)` / `Rigidbody.ApplyImpulseAt(in Vector3 position, in Vector3 force)`：**位置在前，冲量在后**（反射参数名与实机双测试均已证实）。
  - 实测：`mass=100`、`com=(0,0,200)`、`pos=com+(0, 39.37008, 0)`、`impulse=(0, 0, 5000)`：
    - 正确顺序 `(pos, impulse)` → `vel=(0, 0, 50)`、`angVel=(7.62, 0, 0)`
    - 错误顺序 `(impulse, pos)` → `vel=(0, 0.3937, 2)`、`angVel=(-7.3152, 0, 0)`
- s&box 物理单位：**英寸 (`in`) / 千克 (`kg`) / 秒 (`s`) / 弧度 (`rad`)**；冲量换算 `J_engine = J_SI * 39.37008`。
- `Sandbox.WaterWaveMath`：**`CS0122` 不可访问（非 public）**，确认必须采用自研纯 C# `GerstnerWaveField`。
- `BoatEntity` 实机 Play Mode 1.5 s 验证：成功创建（`220` 实体格、`12` 粗碰撞盒、`dryMass=8910 kg`），`submerged=true`，随波浪起伏至 `worldPos=(0,0,8.1173)`、`worldRot=(-0.09296,0.04977,0.00004,0.99443)`，无运行时异常或报错。
- 自动化脚本：[verify_sbox.py](<C:/Pack/SandboxFlood/sim/verify_sbox.py>)（通过 `sbox-cli --project` 启动编辑器、检查编译状态、进 Play Mode 跑反射与物理探针）。

## 6. 架构转向：迁移为原生 `facepunch.sandbox` Addon（2026-12-26）
- 用户拍板采用 **原生 Sandbox Addon（`boatyfight_addon/`，`ParentPackage: facepunch.sandbox`）**，不再重造玩家控制器/武器切换/HUD/Q 键菜单。
- 直接继承 s&box 官方 Sandbox 的：**`PlayerController`、`Citizen` 模型、`1-9` 武器栏、`Q` 键刷物菜单、`E` 键物理搬运、Physgun/Toolgun 焊接、联机大厅**。
- 修复两个试玩核心手感 Bug：
  1. **水炮“推人不推船”**：M1 版船重 `~9000 kg` 而水炮最大冲量仅 `650 N·s`（`Δv = 0.07 m/s`），且向下射击命中自家船时会把整对冲量归零。Addon 版将 `BfBoat` 默认质量调至 **`420 kg`**、`BfWaterCannon` 满蓄冲量调至 **`2600 N·s`**，并在追踪时排除脚下船体将 **100% 反推冲量直接作用到船体**（实测单次喷射 `Δv = +6.19 m/s`，船体滑行丝滑）。
  2. **船载固定炮“没用”**：改为可焊接/独立摆放的 `BfFixedCannon`（`.sent`），配合可 `E`/物理枪搬运的 `35 kg` 大炮弹 `BfCannonShell`（靠近炮尾自动装填，`E` 开炮或空膛切换仰角）；提高炮弹初速至 `24 m/s`、重力 `1.85×`、爆炸半径 `2.0 m`、落水 `2.2×` 造浪灌水（实测单发直接炸穿敌船 **36 格** 船壳并注入 `1.2` 格积水）。
- `.csx` 关键约束记录：s&box `.csx` 静态类禁止静态属性/可写静态字段，只允许 `const`、`static readonly` 和静态方法。
- 原 `boatyfight/`（独立 Game）与 `sim/BoatyFight.Sim.Tests`（纯 C# 无头 16 船 Benchmark）保留作参考与压测内核。



