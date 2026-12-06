# S7-DB-Sync — 西门子 PLC DB 块无扰备份与恢复工具

[![.NET 8](https://img.shields.io/badge/.NET-8.0%20Windows-512BD4)](#从源码构建)
[![Platform](https://img.shields.io/badge/Platform-Win10%20%2F%20Win11%20x64-0078D6)](https://github.com/zkuangda/S7-DB-Sync/releases)
[![Release](https://img.shields.io/github/v/release/zkuangda/S7-DB-Sync)](https://github.com/zkuangda/S7-DB-Sync/releases)

一款面向现场工程师的高兼容、免安装依赖、单文件运行的西门子 PLC 数据块（DB）无扰备份与恢复桌面工具。  
专门解决在 TIA Portal / STEP 7 中修改 DB 块结构或增删变量后重新下载导致数据初始化、原有运行参数丢失的问题。

**核心覆盖场景**：S7-1500/1200 新老固件（含**未开 PUT/GET 的非优化 DB 与优化 DB**）、OPC UA 官方符号接口、S7-300/400 及 S7-200 SMART，完成 **「读取留底 → 修改下载 → 在线对比 → 无扰写回 → 回读验证」** 完整闭环。

![S7-DB-Sync 暗色主界面](docs/screenshot-dark.png)

---

## 核心特性

### 1. 多协议全系列兼容：5 档自动探测 + 7 档清晰手动选择

默认使用 **自动探测 (5 档智能阶梯)**，也可在协议下拉框中**直接手动锁定任意单一档位**（无隐式乱跳，一目了然）：

| 探测顺序 | 手动档位名称 | 适用 PLC 与固件 | 是否需开 PUT/GET | 优化 / 非优化 DB | 特点 |
| :---: | :--- | :--- | :---: | :---: | :--- |
| 第 1 档 | **1500/1200 新固件 · S7CommPlus TLS** | S7-1500 (V2.9+) / S7-1200 (V4.5+) / TIA V17+ | **免 PUT/GET** | **通吃** | 纯托管 BouncyCastle TLS 1.3，支持用户管理/传统密码，非优化 DB 自动显示字节/位偏移 |
| 第 2 档 | **1500/1200 老固件 · S7CommPlus 非TLS** | S7-1500 (V1.5~V2.8) / S7-1200 (V4.0~V4.4) / TIA V13~V16 | **免 PUT/GET** | **通吃** | 跳过 TLS 握手直连老固件 S7CommPlus，无访问密码时免 PUT/GET 读写优化与非优化 DB |
| 第 3 档 | **1500/1200 · OPC UA 符号模式** | S7-1500 (V2.0+) / S7-1200 (V4.4+)（开启 OPC UA Server） | **免 PUT/GET** | **通吃** | 西门子官方跨固件最稳符号接口（默认 TCP 4840），自动协商安全策略（None / SignAndEncrypt），支持匿名与用户名密码，支持浏览暴露的 DB 列表或按符号名读取 |
| 第 4 档 | **1500/1200 传统 PUT/GET (`R0/S1`)** / **S7-300/400 (`R0/S2`)** / **自定义 Rack/Slot** | S7-300/400、CP 卡或已开 PUT/GET 的 1200/1500 | 1200/1500 需开；300/400 默认开 | 仅非优化 DB | 底层升级为 **Sharp7**：支持 S7-300/400 `GetAgBlockInfo` 精确查询 DB 长度（免试探）、读取真实 CPU 订货号/序列号防串机，并支持 S7-300/400 密码解锁 |
| 第 5 档 | **S7-200 SMART (`TSAP 0200/0201`)** | S7-200 SMART | 无需 | V 区 → DB1 | 原始字节模式，自动探测长度并按 PDU 分包读写 |

### 2. 面向现场的符号模式与非优化 DB 增强
- **S7CommPlus（TLS / 非 TLS）与 OPC UA 共享同一套高安全符号引擎**：
  - **一键浏览 PLC 数据块列表（`浏览 DB`）**：连接后自动列出 PLC 上可访问的 DB 号 / 符号名（含 OPC UA `DataBlocksGlobal`、`DataBlocksInstance` 与自定义 Server Interface），勾选即可填入读取。
  - **非优化 DB 偏移可视化**：通过 S7CommPlus 读取 S7-1500/1200 非优化 DB 时，表格直接显示每个变量的真实西门子绝对偏移（`DBX0.0` / `DBB1` / `DBW2` / `DBD4` / `+12`）；若修改 DB 后变量发生偏移挪动，在线 Diff 会明确提示偏移变化并**严格按符号路径精准写回新位置**。
  - 写回时严格按 **「完整符号路径 + 底层数据类型」** 精准匹配：变量已删除/改名自动跳过；数据类型变更（如 `Int` → `Real`）强制跳过，绝不强转。
  - **二分拆包降级写回引擎**：当批量写入混入只读成员、`IEC_TIMER` / `IEC_COUNTER` 受保护字段或 OPC UA `BadNotWritable` 节点导致整包被拒时，自动递归一分为二重试，精准隔离只读项，保障其余有效工艺变量 100% 写入成功。

### 3. 原始字节模式安全红线（S7-300 / 400 / 200 SMART / PUT-GET）
- S7-300/400 优先通过 Sharp7 `GetAgBlockInfo` 一次查询精确字节长度；1200/1500 PUT/GET 与 200 SMART 自动降级为倍增 + 二分探针。
- 严格按 `Math.Min(200, MaxPduSize - 32)` 进行 PDU 自适应分包读写（兼容 S7-300 的 240B PDU）。
- **缩容红线拦截**：若 `当前长度 < 备份长度` 直接红字拦截禁止写回；若 `当前长度 >= 备份长度`，需明确勾选高危偏移确认后方可写入。
- 内置 16 字节/行 Hex 视图与底部 **大端序（Big-Endian）实时多类型解码栏**。

### 4. 全链路 6 道防线
1. **自动落盘与 CRC32 校验**：读取即自动保存至同级 `./Backups/` 并计算 IEEE CRC32，加载历史备份时先验签防篡改。
2. **设备指纹防串机拦截**：写回前比对备份与目标 PLC 的 IP / CPU 型号 / 序列号（S7CommPlus、OPC UA、Sharp7 300/400 均支持提取真实硬件信息），不一致时弹出红字拦截确认弹窗。
3. **在线 Diff 与高级勾选过滤**：同屏对比「备份快照值 vs PLC 当前在线值」，默认仅勾选有差异项；支持按路径、类型、非优化偏移（如 `DBD16`）检索与批量勾选过滤。
4. **演练模式（Dry-Run 只读不写）**：完整执行探测、防串机核验、在线 Diff、长度检查、分包模拟与 `_PreWrite` 留底，**唯独不向 PLC 下发写入报文**。
5. **写前静默留底（后悔药）**：写入前自动静默保存当前 PLC 在线数据为 `*_PreWrite.json`（或 `.bin`），随时可加载回滚。
6. **写后回读校验（Read-back）**：写完立即回读，区分标注 `已写入并校验一致`、`已写入(已被PLC扫描刷新)`、`只读跳过` 等状态。

---

## 快速使用

1. 前往 [Releases 页面](https://github.com/zkuangda/S7-DB-Sync/releases) 下载独立单文件 **`S7DbSync.exe`**（Win10 / Win11 x64 免安装，无需预装 .NET 运行时）。
2. 双击运行，输入 `PLC IP`（OPC UA 也支持直接填 `opc.tcp://IP:4840`）与 `DB 号 / 符号名`（或点击 **`浏览 DB`** 直接从 PLC 勾选），在协议栏保持「自动探测」或直接选择对应手动档位。
3. 点击 **`① 一键读取`** 自动备份留底。
4. 在 TIA Portal / STEP 7 中修改 DB 结构并下载至 PLC。
5. 回到工具，建议首次先勾选 **`演练模式 (只读不写)`** 验证无误后关闭演练，点击 **`② 对比在线值并写回`** 完成核对、无扰恢复与回读校验。

---

## 目录结构

```text
S7DbSync.sln
├── S7DbSync/                     # 主程序 (.NET 8 WinForms + AntdUI)
│   ├── Drivers/
│   │   ├── S7CommPlus/           # S7CommPlusDriver 核心源码（支持 BouncyCastle TLS 1.3 与非TLS老固件）
│   │   ├── IS7Clients.cs         # 统一符号/原始字节抽象接口与 DB 目录模型
│   │   ├── S7SymbolicClient.cs   # S7CommPlus (TLS + 非TLS) 符号与非优化偏移封装
│   │   ├── S7OpcUaClient.cs      # OPC UA 官方符号驱动（自动安全协商、强类型编解码、目录浏览）
│   │   └── S7LegacyClient.cs     # Sharp7 传统 S7 / 200 SMART 封装（精确长度、序列号、密码解锁）
│   ├── Models/                   # 协议挡位目录、Diff 状态、强类型备份模型
│   ├── Services/                 # DB表达式/符号解析、5档探测、长度探针、二分写回、备份校验、大端序解码
│   └── UI/                       # MainForm、DB目录浏览/安全确认弹窗、数据表格模型
├── S7DbSync.Tests/               # xUnit 自动化单元测试
└── docs/                         # 界面预览截图
```

---

## 从源码构建

环境要求：`.NET 8.0+ SDK`（Windows x64）。

```powershell
# 1. 还原与运行全部单元测试
dotnet test S7DbSync.sln -c Release

# 2. 发布独立单文件（自包含，免安装 .NET 运行时）
dotnet publish S7DbSync/S7DbSync.csproj -c Release -r win-x64 -o release
```

---

## 开源致谢与许可说明

- 符号通信协议栈集成了 [thomas-v2/S7CommPlusDriver](https://github.com/thomas-v2/S7CommPlusDriver)（LGPL-3.0）源码，并将原生 OpenSSL 依赖重构为纯托管 [BouncyCastle.Cryptography](https://www.bouncycastle.org/) 2.x 实现，同时扩展了非 TLS 老固件连接路径。
- OPC UA 符号通信使用官方 [OPCFoundation.NetStandard.Opc.Ua](https://github.com/OPCFoundation/UA-.NETStandard)（MIT / RCL）。
- 传统 S7 通信使用 [Sharp7](https://snap7.sourceforge.net/)（LGPL-3.0）。
- 桌面控件库使用 [AntdUI](https://github.com/AntdUI/AntdUI)（Apache-2.0）。
- 本项目遵循 LGPL-3.0 协议开源；请在使用前务必通过「演练模式」与测试环境充分验证，生产现场操作风险自担。
