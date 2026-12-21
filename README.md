# 播深控制 Windows 上位机

面向 Windows 10/11 x64 的 YZ 伺服标定、手动及处方播深控制、播深性能测试与 CANBoard 电压监测工具。C#、.NET 10、WPF。

当前版本为 **1.5.1**。交付包名为 `DepthControl-1.5.1-win-x64.zip`，程序窗口标题显示版本号。[1.5.1 发布说明](docs/RELEASE_1.5.1.md)

## 启动

解压发布包，保留其中所有文件，双击 `DepthControl.exe`。发布包自带 .NET 运行时。
真实设备还需要 GCAN USB 驱动，以及 VC++ 2013 x64 运行库（`MSVCR120.dll`）；安装方法见
[使用说明](docs/USER_GUIDE.md) 和 [厂商 SDK 核查记录](docs/GCAN_SDK.md)。

首次默认 CAN1、500 kbit/s、设备索引0，播深控制仅启用 CANopen ID 11。点动2000 RPM、定位500 RPM、
加速度10000 RPM/s。启动时总开关关闭。手动控制需点击“下发目标”，处方控制需另外点击“开始作业”。

**1.0.1已完成Node12单电机空载实测并修复停止逻辑。** 默认定位采用Bit4上升沿。
若沿用旧配置，请把“定位触发模式”手动切换为Bit4上升沿；原安卓兼容序列在本次电机上不触发定位。
实测使用30 RPM；无负载测试不代表2000 RPM或接执行机构后的停车效果。

选择“模拟设备（离线）”后点击连接即可离线操作，也可以使用：

```powershell
.\DepthControl.exe --simulate
```

模拟设备的反馈用于软件验证，不代表真实机构精度或停止性能。

发布包附带仅接收的诊断工具，可在终端执行 `DepthControl.Diagnostics.exe listen 3 0 0 500000`，
依次指定秒数、设备索引、通道索引、波特率。它使用只听模式，不发送任何 CAN 报文。
不要与主程序同时占用同一盒子。

自行生成的发布包另含 `DepthControl.MotorBench.exe`。`probe`查节点、
`inventory`只读对照EDS、`status`只读查状态；`exercise`和`matrix`会让电机运动，
用于本次无执行机构的30 RPM空载验证。命令格式和原始证据见硬件报告，不要在挂载机构后直接照搬本次测试。

## 处方播深快速体验

GNSS 继续使用 WGS84 经纬度。ArcGIS 导出的 CGCS2000 高斯投影面图层可连同原始 `.prj` 直接加载。首次选择 `Depth` 字段时推荐厘米，0 表示无处方。实机作业前按[使用说明第 8.6 节](docs/USER_GUIDE.md#86-核对-cgcs2000-地块与-wgs84-定位)核对控制点。

1. 进入第六页“处方播深”，点击“演示图”，再点“定位预览”。无需连接 CAN 即可观察模拟轨迹穿过 A 区 30 mm 和 B 区 50 mm。预览不下发目标。
2. 使用自己的地块时，点“选择处方图”，选择 Shapefile 面图层并指定数值型播深字段和单位。在“定位”中配置 GNSS 串口、模拟轨迹或 NMEA 文件回放，核对天线偏移和滞后时间。
3. 作业仅控制 ID 11。先停止预览，确认已完成限位和标定并有新鲜反馈，再打开“控制总开关”并点击“开始作业”。模拟轨迹和回放仅可驱动模拟设备。

**驶出有效区域、定位丢失或速度过低时保持上次目标，条件恢复并连续确认后自动继续。** 已下发的定位可能仍在运动。需要停止时点击“全部停止”。使用步骤及记录格式见[使用说明第 8 节](docs/USER_GUIDE.md#8-处方播深)。实际 GNSS、带载响应和田间精度仍需[现场验收](docs/HARDWARE_ACCEPTANCE.md)。

## 功能

- 按住点动、松开停止；最浅/最深软件限位。
- 直接测量5点标定，或20/40/60/80/100 mm挡块法标定。
- 首个“播深控制与监测”页集中显示 CANopen ID 11 伺服的换算深度、执行状态和手动控制，以及第 1 单体 CANBoard（`0x680`）的在线状态、电压和最近 60 秒双电压曲线。
- ID 11 播深性能测试，支持往返深度梯度、到位停留、单级超时和手动中止。需要采集 CSV 时，使用顶部的文件记录。
- 安卓 `vfremake.servoCalibration` v1 JSON 导入导出。
- 完整CAN收发CSV文件记录、醒目的全局记录状态、按CAN ID实时统计与离线模拟，见[记录说明](docs/CAN_RECORDING.md)。
- 展开“CANBoard 维护”可选第 1–8 行或未配号板，查看所选节点的诊断。
- 当前 dingoFW 直出采数固件的参数读写、回读确认、Flash保存和出厂节点配号。
- CANBoard 研究流开启、关闭、四档采样间隔、自动关闭时间及研究帧统计；本程序同时只开启一块板。

检测节点显示“最近10 ms电压”和“周期平均电压”，单位mV；不做电压到播种深度转换，不参与伺服控制。
固定滤波参数只读；研究流需手动开启，常规监测不自动启用。研究采样间隔1/2/4/10 ms与常规上报周期10–1000 ms分别设置；研究原始帧可记录为CSV，曲线仍显示STATUS电压。不包含施肥和检测节点标定。

检测节点与伺服共用当前 USB-CAN 连接，CANBoard 固定 500 kbit/s。在“播深控制与监测”页展开“CANBoard 维护”，
先读取实际参数，再按需修改并回读。普通参数写入后须另点“保存到节点 Flash”。未配号板基址 `0x6C0`，
配号时只接一块未配号板，并确认目标行未占用。断开或重连不会自动重放配置。

仅检查检测板可执行 `DepthControl.Diagnostics.exe depth-probe 10 0 0`，以正常CAN模式提供ACK，
只发送检测板参数读取请求，不创建伺服控制器。附加`--verify-config`会临时改变上报周期并恢复；
仅当原配置没有未保存修改时，再保存恢复后的配置。报告位于`artifacts/hardware/canboard-时间/`。
附加`--verify-research`会验证四档研究流、自动关闭、手动关闭和1000 Hz持续60秒接收，并恢复原参数；这是会实际改变板卡RAM配置的测试。
不要与主程序或其他占用同一盒子的程序同时运行。

## 开发与构建

安装 .NET 10 SDK 后即可在 Windows 上构建、测试并使用离线模拟。连接实际设备前，按
[GCAN SDK 说明](docs/GCAN_SDK.md)准备 x64 DLL 和驱动，按[运行库说明](prerequisites/README.md)按需安装 VC++ 2013 x64。
如需运行电机台架工具的 EDS 对照功能，请将从设备供应方取得的 EDS 保存为
`reference/YZ_MOTOR_SN2.eds` 后构建，或运行时向 `inventory` 命令传入文件路径。

在工程目录运行：

```powershell
dotnet build DepthControl.sln -c Release
dotnet test tests/DepthControl.Tests/DepthControl.Tests.csproj -c Release
dotnet publish src/DepthControl.Desktop/DepthControl.Desktop.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish/win-x64
```

也可执行 `tools/Build.ps1 -Publish`，或通过 `-Dotnet` 指定 SDK 的 `dotnet.exe`。
发布脚本附带中文说明、厂商SDK来源及硬件验收表，并生成ZIP。
所有项目版本统一在 `Directory.Build.props` 中维护；发布脚本按版本号生成 `artifacts/DepthControl-<版本号>-win-x64.zip` 和对应的 `.sha256` 校验文件。升级版本时同步更新桌面程序 `app.manifest` 的四段版本号及发布说明。

配置默认保存在 `%LOCALAPPDATA%\DepthControl\config.json`。开发验证可用
`--profile <独立目录>` 隔离配置。运行时位置、在线、总开关及待执行命令不会保存。

## 工程结构

- `DepthControl.Core`：标定、处方查图决策、作业调度、CANopen 协议和伺服控制。
- `DepthControl.Prescription`：离线 Shapefile 加载和投影、GNSS 串口与仿真回放、处方配置及作业记录。
- `DepthControl.Can`：GCAN原生接口及模拟设备。
- `DepthControl.Desktop`：中文WPF操作界面。
- `DepthControl.Tests`：计算、协议、传输及控制流程测试。

实际硬件验收请按 [验收表](docs/HARDWARE_ACCEPTANCE.md) 逐项记录。
本项目不修改原安卓工程。实测差异与最终停稳结果见 [硬件与EDS报告](docs/YZ_NODE12_HARDWARE_FINDINGS.md)。
