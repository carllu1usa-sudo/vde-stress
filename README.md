# VDE 算法工程连续压测与内存增长归因工具（v1.2）

面向 **InsWorks VDE（`.tolb`）** 及同类 Windows `.NET Framework 4.8 x64 + Native C++` 视觉 SDK 工程的无人值守连续压测与三层内存增长归因工具。

> 核心定位：**既能低扰动、无人值守地连续运行 5~8 小时压力测试，又能在发现内存增长时，直接定位“增长的这部分内存到底是谁导致的”（C# 类与 GC Root / C++ DLL 与调用栈 / 具体视觉工具节点）。**

---

## 功能特性

- **原工程只读防篡改保护：** 自动创建工作副本并在运行前后校验母本与副本 SHA-256，支持副作用工具（写文件/存图/通信/硬件采集）预检拦截。
- **四种隔离运行模式：**
  - **模式 A（标准连续压测 + 结束无缝六维拆账）：** 预热结束时强制回收一次并空跑约 1 分钟，然后才开始计时，正式阶段内没有任何强制回收；到点封存正式数据后，在同一进程内顺序完成 `GC 前 → 强制完整 GC + LOH 压缩 → Dispose + 清空引用二次 GC` 六维拆账及虚拟内存区域/句柄类型对比。
  - **模式 B（深度根因追因）：** 支持 **ClrMD** 托管堆双快照差分与最短 GC Root 引用链解析 + **提权 `xperf` ETW（`Heap + VirtualAlloc`）** AIFO 原生调用栈聚合 + 归因覆盖率自检。
  - **模式 C（视觉工具节点定位）：** 优先逐工具时间线关联（路径 C1），找出候选；再按依赖顺序逐批启用工具，测出每个工具自己的增长（路径 C2）。结束时禁用、恢复各验证一次。
  - **反复加载：** 在同一进程里反复“加载、运行、关闭、回收”，测每次关闭后留下多少内存、句柄和 GDI/USER 对象。适合需要频繁换型的产线。
- **结果比对：** 给工程换上标准图像运行，把输出和已知真值、经人确认的基准比较，检查误差、3σ 和重复性。第一轮就算错也能发现。
- **计划：** 加入多个工程，每个单独选测试类型和时长，按顺序逐个运行。一项失败不影响下一项，可以定时开始、跳过、停止后接着跑。
- **独立 1 Hz 外部采样与看门狗：** 共享内存 MMF 同步、进程树归集、防 PID 复用、后台非阻塞采集整机 CPU/竞争进程/CPU 频率/硬缺页/GPU 显存；支持单轮超时、停滞、内存硬上限与低磁盘保护，强杀前自动抓取 MiniDump 并解码原生崩溃退出码（如 `0xC0000005`）。
- **自相关稳健统计与离线复算：** 剔除冷加载期、5 分钟滚动谷底（R-7 线性分位）、Newey-West HAC 95% CI + Theil-Sen 复核、相对分布慢态识别、支持离线调整容差与异常严格度重出报告。
- **现代化桌面界面与专业报告：**
  - 图形工作台（`VdeStress.Gui.exe`，基于 WPF-UI 4.3.0）：选工程、选目的、选时长，开始前说明这个时长能回答什么。全程内存曲线、结论和下一步都在窗口里；关掉窗口压测照常进行，重开后自动接上。
  - 单文件离线 HTML 报告：先给结论和下一步，再给证据。

---

## 目录结构

```text
vde-stress-tool/
├── VdeStress.sln                  # .NET Framework 4.8 x64 解决方案
├── build.ps1                      # 一键编译原生 C++ DLL 与全部 .NET 工程至 dist/
├── run-verification.ps1           # 一键运行 Mock SUT 8 项验收 + 真实 VDE 示例验证
├── configs/                       # 5小时正式 / 40分钟模式B / 模式C 二分配置模板
├── docs/                          # 需求规格说明书 (v1.2) 与 VDE 测试工程总方案 (v2.0)
├── tests/VdeStress.Tests/         # 判定与安全逻辑的单元测试，Linux / Windows 均可运行
└── src/
    ├── VdeStress.Common/          # 共享模型、退出码、Win32 原生封装、JobObject、MMF
    ├── VdeStress.Attribution/     # ClrMD 托管差分、VirtualQueryEx/句柄、ETW (xperf)
    ├── VdeStress.Analyzer/        # HAC/Theil-Sen 离线分析引擎、HTML / Markdown 报告
    ├── VdeStress.Host/            # 独立 64MB STA 宿主（真实 VDE 适配器 + 16 节点 Mock）
    ├── VdeStress.Sampler/         # 独立 1Hz 外部采样器与 MiniDump 看门狗
    ├── VdeStress.Cli/             # CLI 控制端、模式 C 二分引擎、Mock 8 项验证套件
    ├── VdeStress.Gui/             # WPF 图形工作台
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

# 单元测试（需要 .NET 8 SDK，不需要 VDE、管理员权限或 Windows）
dotnet test tests/VdeStress.Tests

# 界面截图：用示例数据渲染每个页面的浅色和深色版本
.\dist\VdeStress.Gui.exe --capture-preview .\runs\gui
```

---

## 快速使用

### 图形界面（推荐）
直接双击 `dist\VdeStress.Gui.exe`（或直接双击 `dist\vde-stress.exe` 也会自动拉起图形界面）。

### 命令行 / CI 自动化
```powershell
# 1. 运行 Mock SUT 8 项确定性验收套件
.\dist\vde-stress.exe verify-mock --out .\runs\mock-verify

# 2. 预检真实 .tolb 工程（只读，输出工具树、依赖边与副作用检查）
.\dist\vde-stress.exe preflight --project "<工程.tolb>"

# 3. 模式 A：8 小时正式连续压测 + 结束无缝六维拆账
.\dist\vde-stress.exe run --project "<工程.tolb>" --duration 28800 --warmup 1200 --window 300 --out .\runs\formal

# 4. 模式 B：深度根因归因（管理员终端运行以解锁 ETW Heap+VirtualAlloc 调用栈）
.\dist\vde-stress.exe diagnose --project "<工程.tolb>" --duration 1200 --warmup 180 --out .\runs\diag

# 5. 模式 C：视觉工具节点自动定位
.\dist\vde-stress.exe bisect --project "<工程.tolb>" --strategy auto --step-seconds 300 --warmup 60 --out .\runs\bisect

# 6. 反复加载：看每次关闭工程后留下多少内存
.\dist\vde-stress.exe reload-cycle --project "<工程.tolb>" --duration 1800 --runs-per-cycle 3 --out .\runs\reload

# 7. 计划：多个工程逐个测试（也可以在界面的“计划”页里编辑）
.\dist\vde-stress.exe queue --plan .\configs\queue.example.json --start-at 22:30

# 8. 噪声标定：同一个没有泄漏的工程压测 5 次以上，看本机适合多严的允许值
.\dist\vde-stress.exe calibrate --runs .\runs\formal

# 9. 结果比对：先运行，核对报告后确认为基准，以后每次都和它比较
.\dist\vde-stress.exe verify --suite .\configs\verify.example.suite.json --out .\runs\verify
.\dist\vde-stress.exe approve --run-dir .\runs\verify\<run-folder>

# 10. 离线复算与调整容差重出报告（不重跑被测工程）
.\dist\vde-stress.exe analyze --run-dir .\runs\<run-folder> --tolerance 0.01
```

### 结论怎么读
| 状态 | 含义 |
|---|---|
| 正常 | 增长速度的 95% 区间整体低于允许值（默认 1 MiB/时，`--allowed-growth` 可改） |
| 需关注 / 异常 | 区间整体高于允许值 |
| 证据不足 | 区间跨过允许值：不能说在漏，也不能说没有。需要跑更久 |
| 未评价 | 预热后不足 20 分钟或 12 个窗口，不对泄漏下结论 |

1 分钟和 10 分钟的运行只能说明工程能不能稳定跑，**不能说明内存漏不漏**。这时退出码可能是 `0`；CI 里要把“未评价”当作不通过，请加 `--fail-on-warn`。

### 计划怎么用
界面里点“添加工程”或一次拖入多个 `.tolb`，每一项单独选测试类型和时长，再点“开始计划”。同一个工程可以加多次，做不同的测试。关掉窗口后计划照常进行。

时长可以选固定的几档，也可以选“自定义…”填任意时长（5 秒到 7 天，单位可选秒、分钟、小时）。预热和内存窗口默认按时长自动设置，取消勾选后可以自己填。“测试”页的用法相同。

命令行用同样格式的文件，见 `configs/queue.example.json`。`Mode` 可以是 `run`（标准压测）、`diagnose`（追因）、`bisect`（工具定位，时长指每一步）、`reload-cycle`（反复加载）、`verify`（结果比对，`ProjectPath` 可以是工程或用例集，不需要时长）。相对路径从计划文件所在目录算起。

- 每一项开始前都会重新读取计划，所以运行中可以增加、删除或调整后面的项。
- 已完成的不会重跑；中途被停止的会重跑。加 `--restart` 则全部重来。
- `queue --plan <文件> --stop now`、`after-current`、`skip` 分别是立即停止、跑完当前项后停止、跳过当前项。
- `PauseSeconds` 是两项之间的间隔，默认 5 秒。
- 每次开始都会在结果文件夹里生成一份 `plan-report_日期_时间.html`，把所有任务的结论、耗时、内存和增长放在一页，每完成一项更新一次。界面上点“汇总报告”打开。
- 退出码：全部正常为 `0`，有需要关注的为 `1`，有失败的为 `2`，中途停止为 `4`。

### 结果比对怎么用
压测里的“算法结果”只和第一轮比，不知道第一轮对不对。结果比对用两种依据：

- **真值**：已知的正确答案，例如标定件的直径。写在用例集里。
- **基准**：经人核对并确认过的输出。没有真值的输出靠它发现变化。

**步骤**
1. 写一份用例集（`*.suite.json`，照着 `configs/verify.example.suite.json` 改）。只想看工程自带的图有没有变化时，不用写，直接用 `--project <工程.tolb>`。
2. 运行 `verify`，或在界面的“计划”页添加用例集。
3. 打开报告核对输出，然后点“确认为基准”，或运行 `approve`。基准存在用例集旁边的 `.baseline` 文件夹里，记录确认人和日期，旧基准保留在 `history`。
4. 以后每次运行都自动比较。换 VDE 版本时加 `--vde-root` 指向新版本，就是新旧版本对比。

**用例集里的字段**

| 字段 | 含义 |
|---|---|
| `Images` | 图像送到哪里：`工具路径.输入端` 或 `工具路径.属性`。工具路径用 `preflight` 查看。文件名可以带 `*`，逐张运行 |
| `Values` | 运行前要改的参数，写法相同。每个用例结束后恢复原值 |
| `Expect` | 真值。数值写 `Truth` 和 `Tolerance`（每一次测量的最大误差），可加 `Max3Sigma`；文字写 `Text`，必须完全相同 |
| `ExpectStatus` | 应有的运行状态：`Accept`、`Reject` 或 `Error`。用来检查坏图会不会正确报错 |
| `Repeat` | 每张图运行几次，默认 3。结果不一样就算不对 |
| `Rules` | 某些输出的允差（`Tolerance`）或忽略（`Ignore`），`*` 代表任意字符，后写的优先。默认允差是 0 |

**结论**
- **正确**：真值全部达到，并且和基准一致。
- **不对**：真值超限、和基准不同、重复运行不一致、报错、崩溃或卡死。
- **没有结论**：还没有基准，工程或图像在确认之后改过，缺图，或工具名写错。不能当作通过，退出码是 `1`。

**限制**
- 3σ 至少要 10 个样本。同一张图反复运行只能说明算法稳定，要用多次拍摄的图才能说明成像重复性。
- 图像输出比较的是全部像素，差一个像素就算不同。换显卡后可能有正常差异，需要用 `Rules` 忽略。
- 点云只能通过工具上的文件路径属性输入。AI 的准确率、召回率还不能统计。
- 图像输入和读取依赖 SDK 图像类型能与 Bitmap 互转，目前只在仿照 SDK 写的替身上验证过，第一次在真实 VDE 上用时请先核对。

### 反复加载的结果怎么读
前 5 次（或前 20%）只显示、不计入，因为头几次会加载运行库并建立缓存。至少完成 15 次才下结论。每次平均留下的内存，95% 区间整体高于允许值（默认 0.5 MiB，`--allowed-residue` 可改），而且后半段仍在增加，才算有残留。

### 工具定位的结果怎么读
每一步会在强制回收后多次测量内存，得出每轮增长和误差。差值超过 3 倍误差、并且超过阈值（默认每轮 1 KiB）才算数。工程本身内存波动大时，报告会写明这次能分辨到多小，以及每步要延长多少才能看得更细。

每个被点名的工具都有自己的每轮增长，来自“加入它”和“加入它之前”两次运行的差。只有同时满足下面两点才算验证通过：禁用它们后增长消失，只恢复它们后增长重现。

退出码 `11` 表示没有完全查清。报告会列出还没查清的工具和原因，例如步数用完，或增长分散在很多工具上。工程有 200 个工具、2 个来源时约需 18 步，每步 5 分钟大约 1 个半小时。

### CLI 退出码约定
`0`=通过 (`PASS`) | `1`=需关注或证据不足 (`WARN`) | `2`=红灯失败 (`FAIL`) | `3`=预检阻断 (`PREFLIGHT_ERROR`) | `4`=用户优雅停止 (`USER_ABORTED`) | `5`=看门狗强杀 (`WATCHDOG_KILLED`) | `10`=归因完成 (`DIAG_COMPLETED`) | `11`=部分归因 (`DIAG_PARTIAL`)
