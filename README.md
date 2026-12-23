# VDE 算法工程连续压测与内存增长归因工具（v1.2）

面向 **InsWorks VDE（`.tolb`）** 及同类 Windows `.NET Framework 4.8 x64 + Native C++` 视觉 SDK 工程的无人值守连续压测与三层内存增长归因工具。

> 核心定位：**既能低扰动、无人值守地连续运行 5~8 小时压力测试，又能在发现内存增长时，直接定位“增长的这部分内存到底是谁导致的”（C# 类与 GC Root / C++ DLL 与调用栈 / 具体视觉工具节点）。**

---

## 功能特性

- **原工程只读防篡改保护：** 自动创建工作副本并在运行前后校验母本与副本 SHA-256，支持副作用工具（写文件/存图/通信/硬件采集）预检拦截。
- **三种隔离运行模式：**
  - **模式 A（标准连续压测 + 结束无缝六维拆账）：** 正式阶段零强 GC 扰动；到点封存正式数据后，在同一进程内顺序完成 `GC 前 → 强制完整 GC + LOH 压缩 → Dispose + 清空引用二次 GC` 六维拆账及虚拟内存区域/句柄类型对比。
  - **模式 B（深度根因追因）：** 支持 **ClrMD** 托管堆双快照差分与最短 GC Root 引用链解析 + **提权 `xperf` ETW（`Heap + VirtualAlloc`）** AIFO 原生调用栈聚合 + 归因覆盖率自检。
  - **模式 C（视觉工具节点定位）：** 优先逐工具时间线关联（路径 C1），自动兜底依赖感知多泄漏源二分与禁用反证（路径 C2），无需厂商 PDB 也能收敛到具体问题工具。
- **独立 1 Hz 外部采样与看门狗：** 共享内存 MMF 同步、进程树归集、防 PID 复用、后台非阻塞采集整机 CPU/竞争进程/CPU 频率/硬缺页/GPU 显存；支持单轮超时、停滞、内存硬上限与低磁盘保护，强杀前自动抓取 MiniDump 并解码原生崩溃退出码（如 `0xC0000005`）。
- **自相关稳健统计与离线复算：** 剔除冷加载期、5 分钟滚动谷底（R-7 线性分位）、Newey-West HAC 95% CI + Theil-Sen 复核、相对分布慢态识别、支持离线调整容差与异常严格度重出报告。
- **现代化桌面界面与专业报告：**
  - 基于开源 **WPF-UI 4.3.0**（Windows 11 Fluent Design，MIT）构建的图形工作台（`VdeStress.Gui.exe`），支持拖拽 `.tolb`、三模式卡片与 6 档时长一键快选、浅色/深色主题切换、实时内存曲线图与历史报告中心。
  - 类 **dotMemory** 风格的单文件离线交互 HTML 报告（左侧导航、Canvas 悬浮十字准星、快照对比条、内存构成比例条、可搜索对象/调用栈展开树、白话名词词典）。

---

## 目录结构

```text
vde-stress-tool/
├── VdeStress.sln                  # .NET Framework 4.8 x64 解决方案
├── build.ps1                      # 一键编译原生 C++ DLL 与全部 .NET 工程至 dist/
├── run-verification.ps1           # 一键运行 Mock SUT 7项验收 + 真实 VDE 示例验证
├── configs/                       # 5小时正式 / 40分钟模式B / 模式C 二分配置模板
├── docs/                          # 需求规格说明书 (v1.2) 与 VDE 测试工程总方案 (v2.0)
└── src/
    ├── VdeStress.Common/          # 共享模型、退出码、Win32 原生封装、JobObject、MMF
    ├── VdeStress.Attribution/     # ClrMD 托管差分、VirtualQueryEx/句柄、ETW (xperf)
    ├── VdeStress.Analyzer/        # HAC/Theil-Sen 离线分析引擎、dotMemory 风格 HTML 报告
    ├── VdeStress.Host/            # 独立 64MB STA 宿主（真实 VDE 适配器 + 16 节点 Mock）
    ├── VdeStress.Sampler/         # 独立 1Hz 外部采样器与 MiniDump 看门狗
    ├── VdeStress.Cli/             # CLI 控制端、模式 C 二分引擎、Mock 7 项验证套件
    ├── VdeStress.Gui/             # WPF-UI 4.3.0 Windows 11 Fluent 图形工作台
    └── VdeStress.MockNative/      # MSVC x64 原生 C++ 模拟泄漏/崩溃/卡死 DLL
```

---

## 环境要求与一键构建

- Windows 10 / 11 x64
- .NET SDK（编译用）+ .NET Framework 4.8 Developer Pack / Runtime
- Visual Studio C++ 构建工具（仅编译 `VdeStress.MockNative.dll` 需要）
- Windows Performance Toolkit（`xperf.exe`，模式 B/C 提权原生调用栈追踪需要）
- InsWorks VDE（设置环境变量 `INSWORKS_VDEROOT`）

```powershell
# 一键编译并打包至 dist/
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

---

## 快速使用

### 图形界面（推荐）
直接双击 `dist\VdeStress.Gui.exe`（或直接双击 `dist\vde-stress.exe` 也会自动拉起图形界面）。

### 命令行 / CI 自动化
```powershell
# 1. 运行 Mock SUT 7项确定性验收套件
.\dist\vde-stress.exe verify-mock --out .\runs\mock-verify

# 2. 预检真实 .tolb 工程（只读，输出工具树、依赖边与副作用检查）
.\dist\vde-stress.exe preflight --project "<工程.tolb>"

# 3. 模式 A：8 小时正式连续压测 + 结束无缝六维拆账
.\dist\vde-stress.exe run --project "<工程.tolb>" --duration 28800 --warmup 1200 --window 300 --out .\runs\formal

# 4. 模式 B：深度根因归因（管理员终端运行以解锁 ETW Heap+VirtualAlloc 调用栈）
.\dist\vde-stress.exe diagnose --project "<工程.tolb>" --duration 1200 --warmup 180 --out .\runs\diag

# 5. 模式 C：视觉工具节点自动定位
.\dist\vde-stress.exe bisect --project "<工程.tolb>" --strategy auto --step-seconds 300 --warmup 60 --out .\runs\bisect

# 6. 离线复算与调整容差重出报告（不重跑被测工程）
.\dist\vde-stress.exe analyze --run-dir .\runs\<run-folder> --tolerance 0.01
```

### CLI 退出码约定
`0`=全绿通过 (`PASS`) | `1`=黄灯关注 (`WARN`) | `2`=红灯失败 (`FAIL`) | `3`=预检阻断 (`PREFLIGHT_ERROR`) | `4`=用户优雅停止 (`USER_ABORTED`) | `5`=看门狗强杀 (`WATCHDOG_KILLED`) | `10`=归因完成 (`DIAG_COMPLETED`) | `11`=部分归因 (`DIAG_PARTIAL`)
