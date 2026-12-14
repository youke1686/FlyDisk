# 多会话 iSCSI POC 施工计划（2026-12-09）

> **一句话**：先用一个「不写产品代码」的 POC 回答“多会话能不能突破单会话天花板”。
> **答不上来，或答案是“不能”，就不重构。** 这条路的收益目前不确定，风险却是现成的（partmgr 59）。
> **2026-12-14 优先级调整**：先做 **W8.2 数据安全收口**（`docs/数据安全收口_施工清单_20261214.md`），本计划顺延；
> 理由：多会话会把写回/日志/停止链上的已知缺陷成倍放大（清单 §0.3）。

---

## 0. 接手须知（新对话从这里读）

| 项 | 位置 |
|---|---|
| 仓库 / 分支 | `D:\机械增压\FlyDisk`，工作分支 `feature/dual-mode`；`main` 是发布基线（已含 0.2.0-beta） |
| 规则 | 仓库根 `AGENTS.md`。**最高优先：先给书面计划、等用户确认后才动手**；一个逻辑改动一个提交；两个仓库（origin/hdd）推同一提交 |
| 构建 | `dotnet build "D:\机械增压\FlyDisk\FlyDisk\FlyDisk.csproj" -c Debug -o "D:\机械增压\_build\UI" --nologo` |
| 测试 | 先建 `\_测试\UI\UI.Tests.csproj` 到 `_build\UITests`，再跑 `FlyDisk.UI.Tests.exe`；当前 **272/273**（唯一环境用例除外，以最新 RESULT 为准） |
| 基准 | `w81_bench.ps1 -Drive F -SizeMB 16 -Qd 64 -WarmSeconds 3 -BlockKb 4 -ReuseFile`（**预热不能设 0**，见 AGENTS §4.2） |
| 日志 | `%ProgramData%\FlyDisk\debug-security.log`（8 MB 滚动，跨天，按时间戳读时注意日期） |

---

## 1. 现状（为什么想做多会话）

### 1.1 当前架构

- **一块盘 = 一个 `TargetService`**，各自一个 iSCSI target 实例；
- 端口：`config.ListenPort + index`（默认 3260、3261…）；
- IQN：`iqn.flydisk:acceleration-disk`，第二块起加 `-<index+1>` 后缀（`Form1.BuildSessionConfig`）；
- 盘由 `PhysicalDiskHandle` 独占打开一次，缓存层 `CachedPhysicalDisk`（L1+L2）在其上；
- 命令队列是自研 `ScsiParallelTarget`：读走 K 个 worker，其余单线程 FIFO。

### 1.2 实测天花板（2026-12-08/09，WDC 500GB USB 机械盘，16 MiB 工作集）

| 场景 | 结果 |
|---|---|
| 4K 随机 QD1 | 10,046 IOPS / 0.099 ms |
| 4K 随机 QD32 | 55,093–68,877 IOPS |
| 4K 随机 QD64 | 60,982–65,131 IOPS（238–254 MB/s） |
| 64K 随机 QD32 | 366 MB/s |
| 1 MiB 顺序 QD1 | 512.9 MB/s |

### 1.3 瓶颈判定（已用分段计时证实）

- 接收线程：**3.2 µs/PDU**（解析 0.6 / 校验 1.0 / 分发 1.1 / 入队 1.8）——已不是瓶颈；
- 发送线程：**18.7 µs/PDU**，其中「取响应 49.2 µs」是队列空时的等待（线程一半时间闲着）、组包仅 3.4 µs；
- 同一通路 64K 大块能跑 366 MB/s、4K 只有 254 MB/s ⇒ **不是我们代码的带宽问题，而是“每秒能完成多少条 IO”**；
- 65k IOPS ≈ 15.3 µs/条，已进入 **Windows iSCSI 发起端每 IO 处理成本**的量级。

**结论**：单会话已接近平台天花板。多会话的假设是“发起端按会话并行”，但**这条假设尚未验证**。

---

## 2. 目标与判据（先定死，避免“改完了才发现没意义”）

| 结论 | 判据 |
|---|---|
| **成功** | 4K 随机 QD64 **≥ 1.6× 基线**（≥ 98k IOPS），且 QD1 不退化（≥ 9k IOPS），全程无路径错误 |
| **无收益** | QD64 提升 **< 1.2×** ⇒ 不投入重构，转为接受平台上限 |
| **判死（立即停）** | 出现 partmgr 59「冗余路径」、卷不挂载、或第二个会话让第一个会话断开 |

---

## 3. POC-0：不写一行代码，先回答“Windows 能不能用两个会话服务一条卷”

> **这一步是整条路的生死判定，半天内做完。** 已核实的平台事实：
> 本机 **没有 `MSMPIO` 服务、也没有安装 MPIO 功能**（`Get-Service MSMPIO` 不存在）。
> 没有 MPIO/DSM，Windows 不会把两个 iSCSI 会话聚合成“同一块盘的两条路径”。

### 3.1 要回答的三个问题

| # | 做法 | 观察点 |
|---|---|---|
| a | 对同一 target（同 IQN、同端口）**再登录一次**（`iscsicli LoginTarget ...`），看行为 | 被拒？还是变成两个会话指向同一 LUN？后者才有“多会话”的前提 |
| b | 用两个 target（不同端口/IQN）暴露**同一块盘**（当前需要临时改代码或用两台实例，见 3.2） | 磁盘管理里出现**几块盘**？partmgr 是否报 59？盘符/卷挂不挂得上 |
| c | （可选）装 `MultipathIo` 功能 + MSMPIO，再重复 b | 两个会话能否被认成一条多路径卷（MPIO 的 DSM 是否认我们这种非标准 target） |

### 3.2 怎么在不改产品代码的情况下做 b

- 现有产品做不到（盘被独占，只能一个进程打开一次）；
- **最省的办法**：临时写一个 20 行的测试小工具（放 `_测试` 里，不进产品）：
  1. `PhysicalDiskHandle.Open(disk)` 独占打开一块测试盘（**用 EAGET 那块 G:，别用有数据的盘**）
  2. 用 `CachedPhysicalDisk` 包一层（或直接 `PhysicalDiskHandle`，只要能当 LUN 后端）
  3. 起两个 `VirtualSCSITarget` + `ISCSIServer`，端口 3260/3261、IQN `...-poc1`/`-poc2`
  4. 用 `iscsicli` 分别登录两个会话，然后在磁盘管理/`Get-Disk` 里看结果
- 这个工具只验证“两个会话能不能服务同一条卷”，**不带缓存、不带 L2**，风险最小。

### 3.3 POC-0 的三种结局

| 结局 | 含义 | 下一步 |
|---|---|---|
| 出现两块盘 / 报 partmgr 59 | Windows 把它们当两条**独立**路径或认为冗余 | **判死**：多会话方向在当前形态不可行，转 §7 |
| 只认一个会话，第二个 Login 被拒 | 发起端不支持 | **判死** |
| 装了 MPIO 后能认成一条多路径卷 | 有戏 | 进 POC-1（§4），但成本要重新评估（需装系统功能） |

---

## 4. POC-1：代码方案（**只有 POC-0 通过才做**）

### 4.1 开关

`config.json` 隐藏项 `SessionsPerDisk`（默认 1，界面不提供）。1 = 与现在完全一致。

### 4.2 结构

```text
一块盘：
  PhysicalDiskHandle（独占打开一次）
    └─ CachedPhysicalDisk（一份 L1/L2，一份写回缓冲）
         ├─ VirtualSCSITarget + ISCSIServer  （端口 base + 0，IQN ...-1s1）
         └─ VirtualSCSITarget + ISCSIServer  （端口 base + 1，IQN ...-1s2）
```

- 端口分配要扩展为 `base + diskIndex * N + sessionIndex`（现在的 `base + index` 只索引盘）；
- IQN 后缀改为 `-<disk+1>s<session+1>`；
- **线程数**：`ScsiParallelTarget` 的读 worker 目前 4/盘，N=2 时若不调整会变成 8/盘——必须按 N 分摊（例如总 4~6 个），否则线程与锁竞争会抵消收益。

### 4.3 必须一起考虑的三个正确性问题

1. **写序**：两个会话之间没有任何顺序保证（SCSI 的顺序只在单连接内成立）。
   建议：**写只允许 session0**，其余会话对写回 `CHECK CONDITION`。需在 POC 中确认 Windows 的反应（会不会把卷标只读/卡死）。
2. **停止语义**：`TargetService` 的 `IsIdle`、连接计数、iSCSI 登出、W8.0 停止安全门都按“一个 target/一条会话”写的；N>1 要改成“一块盘 N 条会话全空闲”。
3. **缓存共享**：`CachedPhysicalDisk` 目前假设一个 target 串行喂命令；两个 target 并发调用会让 `_ioLock`/hazard 表的并发度翻倍——**必须先审一遍线程安全边界**，再决定 N。

### 4.4 验收

- §2 的性能判据；
- `Get-NetTCPConnection` 显示 2 条 ESTABLISHED（同盘）；
- 回归 **W8.0 用例 1/2/6**（空闲停止、写入中拒绝、两盘互不牵连）；
- `debug-security.log` 无 partmgr 59 / 冗余路径；
- 静态测试补：按 N 分配端口/IQN 的纯函数、共享 `CachedPhysicalDisk` 的并发读。

---

## 5. 风险清单

| 风险 | 说明 | 缓解 |
|---|---|---|
| **partmgr 59 冗余路径** | 项目历史上踩过（见 `docs/iSCSI克隆盘被判冗余路径_排障记录.md`），两个会话极可能重新触发，且它会**拒绝挂载卷** | POC-0 第一个验；触发即判死 |
| 跨会话写序丢失 | 两个会话的写可能乱序到达 | 写只走 session0 |
| 线程/锁竞争 | N 倍 worker × N 倍入队，可能回到“锁车队” | 按 N 分摊 worker；复用已无锁化的 `CommandQueue` |
| 停止/账本复杂化 | 同一块盘的 N 条会话要一起登出、账本只提交一次 | 每个 `TargetService` 管 N 个 target，取消“一会话一服务”的假设 |
| 系统级改动 | MPIO 是 Windows 功能 | 需用户明确同意 |

---

## 6. 回退

- 开关默认 1；N>1 的代码路径全在分支里，改回默认即恢复现状；
- 不升 `SchemaVersion`；不删任何现有代码；
- 每个提交都能单独 `git revert`。

---

## 7. 若判死：更有价值的备选方向

1. **QD1 单 IO 延迟**（当前 0.099 ms，已接近本地 NVMe 的 0.090 ms）——投入产出比低；
2. **大块吞吐**（64K 366 MB/s、1 MiB 513 MB/s）——受 TCP/拷贝限制，可作为独立课题；
3. **多盘并行**（已支持，两盘互不牵连）——比“单盘多会话”更现实；
4. **减少每 IO 固定成本**：目前我们进程内只占 ~26 µs（接收 3.2 + 执行 8.8 + 发送 ~14），其余在 Windows 侧，能动的空间已经很小。

---

## 8. 需要用户敲定的（开工前）

1. **是否允许装 Windows 的 MPIO 功能**（系统级改动，可能要重启）？
2. **写只走 session0** 这个折衷能接受吗？（多会话只加速读）
3. N 取 **2** 还是 **4**？（先 2，成功再试 4）
4. POC-0 用 **EAGET（G:）** 那块盘做实验可以吗（会独占它，测试期间 G: 不可用）？

---

## 9. 相关文件与既有结论

| 内容 | 位置 |
|---|---|
| W8.1 性能结论与踩坑 | `AGENTS.md` §2.8；W8.1 原计划已归档到 `归档/docs_20261214/`，A-2 的新设计见 `docs/数据安全收口_施工清单_20261214.md` §3.4 |
| 停止安全门（会被多会话影响） | `AGENTS.md` §2.1、`docs/W8.0_停止安全门_真机验收记录.md`（施工计划已归档） |
| partmgr 59 历史 | `docs/iSCSI克隆盘被判冗余路径_排障记录.md` |
| 端口/IQN 分配 | `FlyDisk/Form1.cs` 的 `BuildSessionConfig` |
| target 组装与停止 | `FlyDisk/Engine/TargetService.cs` |
| 命令队列/并行读 | `FlyDisk/Engine/ScsiParallelTarget.cs`、`CachedPhysicalDisk.cs` |
| 发起端登录/登出 | `FlyDisk/Engine/IscsiInitiator.cs` |
