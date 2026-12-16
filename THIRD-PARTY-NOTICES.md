# 第三方组件与许可证（Third-Party Notices）

本项目（FlyDisk）自身以 **GNU GPL v3 或更新**（GPL-3.0-or-later）发布（全文见仓库根目录 `LICENSE`）。分发时，除 `LICENSE` 外，还应随附本文件，以及本文件列出的第三方许可证全文（都在 `FlyDisk\Licenses\` 下）。

---

## 一、随程序分发的库

| 组件 | 版本 | 在本项目中的用途 | 许可证 | 许可证文本 |
| --- | --- | --- | --- | --- |
| ISCSI（fork：`FlyDisk.ISCSI`） | 1.5.6 | iSCSI target，PDU 编解码，登录协商，SCSI 命令分发；**W6-1 起改为仓库内源码编译**（`FlyDisk.ISCSI/`） | LGPL-3.0-or-later | `LGPL-3.0-or-later.txt` + `GPL-3.0.txt` |
| DiskAccessLibrary | 1.6.3 | `Disk` 等磁盘基类（`CachedPhysicalDisk` 继承 `Disk`） | LGPL-3.0-or-later | 同上 |
| DiskAccessLibrary.Win32 | 1.6.3 | `PhysicalDiskControl`：磁盘几何，联机状态，设备号，设备描述符 | LGPL-3.0-or-later | 同上 |
| System.ServiceProcess.ServiceController | 10.0.12 | 启动 MSiSCSI 服务 | MIT | `dotnet-runtime-LICENSE-MIT.txt` + `ServiceController-THIRD-PARTY-NOTICES.txt` |
| AntdUI | 2.4.22 | WinForms 控件与主题（窗口 / 导航 / 按钮 / 输入 / 卡片 / 深浅色），主框架与 T1–T4 弹窗使用 | Apache-2.0 | `AntdUI-LICENSE-Apache-2.0.txt` |

**版权声明**

- ISCSI，DiskAccessLibrary，DiskAccessLibrary.Win32：Copyright © Tal Aloni 2012-2024
  - 来源：https://github.com/TalAloni/iSCSIConsole ，https://github.com/TalAloni/DiskAccessLibrary
- System.ServiceProcess.ServiceController：Copyright (c) .NET Foundation and Contributors
  - 来源：https://github.com/dotnet/dotnet
- AntdUI：Copyright (c) AntdUI contributors
  - 来源：https://github.com/AntdUI/AntdUI

**LGPL-3.0 合规要点（前三个库）**

1. 随分发附上 LGPL-3.0 全文与 GPL-3.0 全文（LGPL-3.0 正文通过引用并入 GPL-3.0 条款），以及上方的版权声明。
2. 不得单独出售这些库。
3. 使用者应能自行替换这些库。本项目以 .NET 程序集形式引用它们（非静态链接），替换方式是换掉对应的 `FlyDisk.ISCSI.dll`，`DiskAccessLibrary.dll`，`DiskAccessLibrary.Win32.dll`。
   注意：当前发布配置 `PublishSingleFile=true`（见 `FlyDisk\Properties\PublishProfiles\FolderProfile.pubxml`）会把这些程序集打进单个 exe，替换不便。建议随分发同时提供一个非单文件的发布包（`dotnet publish -p:PublishSingleFile=false`）。

---

## 一之二、并入的源码（非独立库）

| 组件 | 版本 / 来源 | 在本项目中的用途 | 许可证 | 许可证文本 |
| --- | --- | --- | --- | --- |
| Handle2 | https://github.com/PolarGoose/Handle2 （2022） | 句柄表枚举与对象名/类型查询，改编后放在 `FlyDisk\Engine\HandleScan\`（`NtDll.cs` / `WinApi.cs` / `ProcessUtils.cs` / `HandleInfoRetriever.cs`） | MIT | `Handle2-LICENSE-MIT.txt` |

**版权声明**：Copyright (c) 2022 PolarGoose

---

## 一之三、fork 的源码：FlyDisk.ISCSI（W6-1）

| 组件 | 版本 / 来源 | 在本项目中的用途 | 许可证 | 位置 |
| --- | --- | --- | --- | --- |
| FlyDisk.ISCSI | 上游 ISCSI 1.5.6（https://github.com/TalAloni/iSCSIConsole 的 `ISCSI/` + `Utilities/`） | iSCSI 协议层与 SCSI 命令分发；主程序以 `ProjectReference` 引用 | LGPL-3.0-or-later | `FlyDisk.ISCSI/`（`ISCSI/` + `Utilities/`，保留原始版权头） |

**版权声明**：Copyright © Tal Aloni 2012-2024

**改动说明（均为 FlyDisk 增量，文件内以“FlyDisk 增量”注释标出；共 11 个文件）**：

1. `ISCSI/SCSITarget/VirtualSCSITarget.cs`：`SynchronizeCache10/16` 真正调用 `IFlushableBlockDevice.Flush()/FlushRange()`（上游直接返回 Good）；Write6/10/16 解析并执行 FUA；Caching 页的 WCE/RCD 可配置（默认 WCE=0、RCD=1）；W8.1 热路径日志门禁（先判级别再格式化）。
2. `ISCSI/SCSI/SCSICommandDescriptorBlock/SCSICommandDescriptorBlock.cs`：补 `SynchronizeCache16`（0x91）的解析与分发；10/16 字节 CDB 解析并回写 FUA 位。
3. `ISCSI/ISCSI.Server/ISCSISession.cs`：`IsFirstCmdSNPreceding` 由 `2 ^ 31 - 1`（异或，实际 28）改为 `(1u << 31) - 1`。
4. `Utilities/Threading/CountdownLatch.cs`、`ISCSI/ISCSI.Server/ConnectionManager.cs`、`ISCSI/ISCSI.Server/ISCSIServer.Logout.cs`：登出/连接释放等待加 10 秒超时，避免一条卡住的 SCSI 命令永久挂住停止流程。
5. `ISCSI/SCSITarget/IFlushableBlockDevice.cs`（新增）：`IFlushableBlockDevice` 接口（`DiskAccessLibrary.Disk` 没有 Flush，故旁挂）。
6. `ISCSI/ISCSI.Server/ISCSITarget.cs`：Caching 页 WCE 可配置（写透传 false，写回由 TargetService 置 true）。
7. `ISCSI/ISCSI.Server/ISCSIServer.cs`、`ISCSI/ISCSI.Server/ISCSIServer.PDUProcessor.cs`：W8.1 日志门禁、接收/解析/校验/分发/入队与发送分段计时、收发缓冲加大、响应攒批发送（scatter-gather，单次 16 条或 64 KiB 封顶）。
8. `ISCSI/SCSITarget/SCSITarget.cs`：W8.2-7 命令队列 worker 异常隔离（错误完成当前命令/回调）并补 `Stop()`/`WorkerAlive` 收尾，修复原库 worker 线程永不退出。

**改动说明**：只调整了命名空间与文件布局；删除了 CLI 外壳、盘符转换器与模块扫描；过滤判据改为"句柄原始设备路径是否以目标盘的卷前缀开头"，并加入取消与进度回调。原实现的 `Watchdog` / `WorkerThreadWithDeadLockDetection` 未采用（它会留下无法终止的线程）。

---

## 二、随程序分发的资源

| 资源 | 用途 | 许可证 | 许可证文本 |
| --- | --- | --- | --- |
| `fusion-pixel-12px-proportional-zh_hans.ttf`（Fusion Pixel Font） | 主窗口标题与副标题的像素字体，嵌入 exe | SIL OFL 1.1（字体本体），MIT（工具链） | `fusion-pixel-font-LICENSE-OFL.txt` + `fusion-pixel-font-LICENSE-MIT.txt` |

**版权声明**：Copyright (c) 2022, TakWolf（https://takwolf.com ，https://github.com/TakWolf/fusion-pixel-font）

**OFL 1.1 要点**

1. 随分发保留版权声明与许可证全文。
2. 不得单独出售字体本身；随本软件分发（含随软件收费）是允许的。
3. 若修改了字体（子集化，调整字模等），衍生字体必须继续以 OFL 发布。本字体**未声明 Reserved Font Name**，故名称使用不受额外限制。
4. OFL 只约束字体及其衍生字体，不约束本项目的源代码，也不约束用该字体渲染出的内容。

---

## 三、.NET 运行时

当前发布配置为框架依赖发布（`SelfContained=false`），运行时由用户机器提供，**不随本程序分发**，因此无需随附运行时的许可证。

若日后改为自包含发布（`SelfContained=true`）或自带运行时的单文件发布，需追加随附 `dotnet/runtime` 的 `LICENSE.TXT`（MIT）与 `THIRD-PARTY-NOTICES.TXT`。

---

## 四、仅构建期使用，不随程序分发

| 工具 | 用途 |
| --- | --- |
| Inkscape | 把 `FlyDisk\icons\` 下的 `大/中/小图标-浅/深.svg` 转成同目录 `light`、`dark` 子目录里的 PNG（见 `convert-icons.bat`） |
| ImageMagick | 把上述 PNG 合成为 `FlyDisk\icons\icon-light.ico`，`FlyDisk\icons\icon-dark.ico`（见 `pack-icons.bat`） |

这些工具只用于生成资源，其产物（ICO/PNG）不构成对工具的衍生，故不必列入分发声明；此处登记仅为说明构建链。

---

## 五、许可证文本清单

| 文件 | 覆盖对象 |
| --- | --- |
| `LGPL-3.0-or-later.txt` | FlyDisk.ISCSI（fork 自 ISCSI），DiskAccessLibrary，DiskAccessLibrary.Win32 |
| `GPL-3.0.txt` | 上者的引用条款（LGPL-3.0 并入 GPL-3.0） |
| `dotnet-runtime-LICENSE-MIT.txt` | System.ServiceProcess.ServiceController（.NET 运行时的 MIT 许可） |
| `ServiceController-THIRD-PARTY-NOTICES.txt` | .NET 运行时所用第三方组件声明（随该程序集分发） |
| `fusion-pixel-font-LICENSE-OFL.txt` | Fusion Pixel Font 字体本体 |
| `fusion-pixel-font-LICENSE-MIT.txt` | Fusion Pixel Font 工具链 |
| `AntdUI-LICENSE-Apache-2.0.txt` | AntdUI（WinForms 控件与主题） |

---

## 六、本项目自身的许可证

本项目（FlyDisk）以 **GNU GPL v3 或更新**（GPL-3.0-or-later）发布，全文见仓库根目录 `LICENSE`，每个源文件顶部亦带有版权与授权声明。

**与第三方许可证的兼容性复核**

- LGPL-3.0-or-later 组件（FlyDisk.ISCSI，DiskAccessLibrary，DiskAccessLibrary.Win32）：LGPLv3 明确允许与 GPLv3 作品组合，方向兼容；仍须满足第一节的声明与可替换要求。
- MIT 组件（System.ServiceProcess.ServiceController）：MIT 与 GPLv3 兼容，保留版权与许可声明即可。
- Apache-2.0 组件（AntdUI）：与 GPLv3 双向兼容；保留版权与许可声明，`AntdUI.dll` 可替换。
- Fusion Pixel Font（SIL OFL 1.1）：字体以资源形式随程序分发，字体本身继续适用 OFL，不因宿主程序改用 GPLv3 而改变；OFL 亦明确不限制作该字体渲染出的内容与宿主软件代码。

上述第三方代码并未并入本项目自身的 GPL 授权范围，各自许可证互不影响。
