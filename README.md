# S7-DB-Sync — 西门子 PLC DB 块无扰备份与恢复工具

[![.NET 8](https://img.shields.io/badge/.NET-8.0%20Windows-512BD4)](#从源码构建)
[![Platform](https://img.shields.io/badge/Platform-Win10%20%2F%20Win11%20x64-0078D6)](https://github.com/zkuangda/S7-DB-Sync/releases)
[![Release](https://img.shields.io/github/v/release/zkuangda/S7-DB-Sync)](https://github.com/zkuangda/S7-DB-Sync/releases)

一款面向现场工程师的高兼容、免安装依赖、单文件运行的西门子 PLC 数据块（DB）无扰备份与恢复桌面工具。  
专门解决在 TIA Portal / STEP 7 中修改 DB 块结构或增删变量后重新下载导致数据初始化、原有运行参数丢失的问题。

**全程无需在 PLC 内部编写任何通信程序或点表配置**，通过标准 TCP 102 端口即可完成 **「读取留底 → 修改下载 → 在线对比 → 无扰写回 → 回读验证」** 完整闭环。

![S7-DB-Sync 暗色主界面](docs/screenshot-dark.png)

---

## 核心特性

### 1. 双协议全系列兼容 & 4 档智能探测
默认使用 **智能自动识别**（每档 2 秒超时快速降级），也可在「高级设置」中手动指定协议、Rack/Slot、用户名与 CPU 访问密码：

| 探测顺序 | 协议栈 | 适用 PLC 系列 | 特点 |
| :--- | :--- | :--- | :--- |
| 第 1 档 | **S7CommPlus (TLS 1.3 / OMS+)** | S7-1200 (V4.5+)、S7-1500 (V2.9+)、TIA V17/V18/V19+ | 无需开 PUT/GET，优化块与非优化块通吃，纯托管 BouncyCastle TLS 1.3 加密握手，支持用户管理/传统密码认证 |
| 第 2 档 | **S7 传统协议 (`Rack=0, Slot=2`)** | S7-300 / S7-400 | 原始字节模式，自动倍增 + 二分探测 DB 长度 |
| 第 3 档 | **S7 传统协议 (`Rack=0, Slot=1`)** | 老固件 S7-1200 / S7-1500（开启 PUT/GET） | 原始字节模式，兼容不支持 TLS 的旧固件 |
| 第 4 档 | **S7 传统兜底 (`Rack=0, Slot=3`) & S7-200 SMART** | S7-400/CP 卡、S7-200 SMART (`TSAP 0x0200/0x0201`, V区→DB1) | 兼容特殊机架/槽号与 200 SMART |

### 2. 严格的协议安全边界（高危红线）
- **符号模式（S7-1200 / S7-1500）**：
  - 定向单 DB 浏览（仅拉取目标 DB 的 TypeInfo，不扫描整机所有块），自动展开嵌套 UDT / Struct / Array 为扁平点分路径（如 `DB100.Batch.Hopper[0].Setpoint`）。
  - 写回时严格按 **「完整符号路径 + 底层数据类型」** 精准匹配：即使在 DB 中间插删变量导致偏移变化，同名同类型变量仍可安全恢复；变量已删除/改名自动跳过；数据类型变更（如 `Int` → `Real`）强制跳过，绝不强转。
  - **二分拆包降级写回引擎**：当批量写入混入只读成员、`IEC_TIMER` / `IEC_COUNTER` 受保护字段导致整包被 PLC 拒绝时，自动将批次递归一分为二重试，精准隔离出错单点，保障其余有效工艺变量 100% 写入成功。
- **原始字节模式（S7-200 SMART / S7-300 / S7-400 / 老固件）**：
  - 自动探测 DB 字节长度（倍增探上界 + 二分定位），严格按 `Math.Min(200, MaxPduSize - 32)` 进行 PDU 自适应分包读写（兼容 S7-300 的 240B PDU）。
  - **缩容红线拦截**：写前比对当前 PLC 长度与备份长度，若 `当前长度 < 备份长度` 直接红字拦截禁止写回。
  - **高危偏移确认**：若 `当前长度 >= 备份长度`，明确告知长度变化，强制勾选「原有变量偏移未变（仅末尾追加或结构未变）」后方可写入。
  - 内置 16 字节/行 Hex 视图与底部 **大端序（Big-Endian）实时多类型解码栏**（点击任意字节即时解码 `Bool[0..7]`、`Byte`、`Int16`、`UInt16`、`DInt32`、`Real`）。

### 3. 全链路 6 道防线
1. **自动落盘与 CRC32 校验**：读取即自动保存至同级 `./Backups/` 并计算 IEEE CRC32，加载历史备份时先验签防篡改。
2. **设备指纹防串机拦截**：写回前比对备份与目标 PLC 的 IP / CPU 型号 / 序列号，不一致时弹出红字拦截确认弹窗。
3. **在线 Diff 与高级勾选过滤**：同屏对比「备份快照值 vs PLC 当前在线值」，默认仅勾选有差异项；支持关键字检索、状态筛选与批量反选/取消勾选（快速剔除计时器、HMI 瞬态位等）。
4. **演练模式（Dry-Run 只读不写）**：完整执行探测、防串机核验、在线 Diff、长度检查、分包模拟与 `_PreWrite` 留底，**唯独不向 PLC 下发写入报文**。
5. **写前静默留底（后悔药）**：写入前自动静默保存当前 PLC 在线数据为 `*_PreWrite.json`（或 `.bin`），随时可加载回滚。
6. **写后回读校验（Read-back）**：写完立即回读，区分标注 `已写入并校验一致`、`已写入(已被PLC扫描刷新)`、`只读跳过` 等状态。

### 4. 其他实用能力
- **多 DB 批量操作**：`DB 号` 支持单号（`100`）、逗号列表（`100,101,105`）与区间表达式（`100-103`）。
- **大 DB 流畅分页**：表格内置分页与异步取消（`CancellationToken`），大 DB 浏览不卡顿 UI。
- **暗色/浅色主题与高 DPI 适配**：默认暗色界面，支持 100%~200% DPI 与多分辨率自适应缩放。
- **参数自动记忆**：同级 `settings.json` 与 `recent.json` 自动记住上次填写的 PLC IP、DB 表达式、协议模式、Rack/Slot、用户名、原始字节数、演练模式与主题偏好，并支持最近 10 台 PLC 快速下拉切换。

---

## 快速使用

1. 前往 [Releases 页面](https://github.com/zkuangda/S7-DB-Sync/releases) 下载独立单文件 **`S7DbSync.exe`**（Win10 / Win11 x64 免安装，无需预装 .NET 运行时）。
2. 双击运行，输入 `PLC IP` 与 `DB 号`（如 `100` 或 `100-103`），点击 **`① 一键读取`** 自动备份留底。
3. 在 TIA Portal / STEP 7 中修改 DB 结构并下载至 PLC。
4. 回到工具，建议首次先勾选 **`演练模式 (只读不写)`** 验证无误后关闭演练，点击 **`② 对比在线值并写回`** 完成核对、无扰恢复与回读校验。

---

## 本地备份目录与格式

程序自动在同级目录创建 `./Backups/`：
- 符号模式：`{IP}_DB{编号}_{yyyyMMdd_HHmmss}.json`（含 `schemaVersion`、`plcIp`、`cpuInfo`、`crc32` 及强类型 `datatypeId`/`softdatatypeId`/`rawBase64`）
- 原始字节模式：`{IP}_DB{编号}_{yyyyMMdd_HHmmss}.bin` + 同名 `.meta.json`
- 写前静默快照：文件名自动附加 `_PreWrite` 后缀

---

## 目录结构

```text
S7DbSync.sln
├── S7DbSync/                     # 主程序 (.NET 8 WinForms + AntdUI)
│   ├── Drivers/
│   │   ├── S7CommPlus/           # S7CommPlusDriver 核心源码（已适配 BouncyCastle 2.x TLS 1.3 & Zlib）
│   │   ├── IS7Clients.cs         # 可测试双协议抽象接口
│   │   ├── S7SymbolicClient.cs   # S7CommPlus 符号模式封装
│   │   └── S7LegacyClient.cs     # S7netplus 传统协议封装
│   ├── Models/                   # 协议配置、Diff 状态、强类型备份模型
│   ├── Services/                 # DB表达式解析、连接探测、长度探针、二分写回、备份校验、大端序解码
│   └── UI/                       # MainForm、安全拦截/确认弹窗、数据表格模型
├── S7DbSync.Tests/               # xUnit 自动化单元测试（31 项核心场景测试）
└── docs/                         # 界面预览截图
```

---

## 从源码构建

环境要求：`.NET 8.0 SDK`（Windows x64）。

```powershell
# 1. 还原与运行全部单元测试
dotnet test S7DbSync.sln -c Release

# 2. 发布独立单文件（自包含，免安装 .NET 运行时）
dotnet publish S7DbSync/S7DbSync.csproj -c Release -r win-x64 -o release
```

---

## 开源致谢与许可说明

- 符号通信底层协议栈集成了 [thomas-v2/S7CommPlusDriver](https://github.com/thomas-v2/S7CommPlusDriver)（LGPL-3.0）源码，并将原生 OpenSSL 依赖重构为纯托管 [BouncyCastle.Cryptography](https://www.bouncycastle.org/) 2.x 实现。
- 传统 S7 通信使用 [S7netplus](https://github.com/S7NetPlus/s7netplus)（MIT）。
- 桌面控件库使用 [AntdUI](https://github.com/AntdUI/AntdUI)（Apache-2.0）。
- 本项目遵循 LGPL-3.0 协议开源；请在使用前务必通过「演练模式」与测试环境充分验证，生产现场操作风险自担。
