# 播深控制 Windows 上位机

面向 Windows 10/11 x64 的 YZ 伺服标定、深度下发与 CANBoard 播深电压监测工具。C#、.NET 10、WPF。

## 启动

解压发布包，保留其中所有文件，双击 `DepthControl.exe`。发布包自带 .NET 运行时。
真实设备还需要 GCAN USB 驱动，以及 VC++ 2013 x64 运行库（`MSVCR120.dll`）；安装方法见
[使用说明](docs/USER_GUIDE.md) 和 [厂商 SDK 核查记录](docs/GCAN_SDK.md)。

首次默认 CAN1、500 kbit/s、设备索引0、8路节点11–18。点动2000 RPM、定位500 RPM、
加速度10000 RPM/s。总开关启动关闭，编辑目标不会触发运动，必须点击下发。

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

发布包另含`DepthControl.MotorBench.exe`及未经修改的原始EDS参考副本：`probe`查节点、
`inventory`只读对照EDS、`status`只读查状态；`exercise`和`matrix`会让电机运动，
用于本次无执行机构的30 RPM空载验证。命令格式和原始证据见硬件报告，不要在挂载机构后直接照搬本次测试。

## 功能

- 按住点动、松开停止；最浅/最深软件限位。
- 直接测量5点标定，或20/40/60/80/100 mm挡块法标定。
- 线性拟合、逐路与全部目标下发、状态反馈和全部停止。
- 安卓 `vfremake.servoCalibration` v1 JSON 导入导出。
- 完整CAN收发CSV文件记录、醒目的全局记录状态、按CAN ID实时统计与离线模拟，见[记录说明](docs/CAN_RECORDING.md)。
- CANBoard 第1–8行及未配号板的实时电压、诊断和最近60秒双电压曲线。
- 当前 dingoFW 直出采数固件的参数读写、回读确认、Flash保存和出厂节点配号。

检测节点显示“最近10 ms电压”和“周期平均电压”，单位mV；不做电压到播种深度转换，不参与伺服控制。
固定滤波参数只读；常规监测不启用研究流。不包含施肥、GNSS、处方图、检测节点标定和自动播深试验流程；CAN原始报文可独立记录为CSV。

检测节点与伺服共用当前USB-CAN连接，CANBoard固定500 kbit/s。使用第五个“播深监测”页面，
先读取实际参数，再按需修改并回读；普通参数写入后须另点“保存Flash”。未配号板基址0x6C0，
配号时只接一块未配号板，并确认目标行未占用。断开或重连不会自动重放配置。

仅检查检测板可执行 `DepthControl.Diagnostics.exe depth-probe 10 0 0`，以正常CAN模式提供ACK，
只发送检测板参数读取请求，不创建伺服控制器。附加`--verify-config`会临时改变上报周期并恢复；
仅当原配置没有未保存修改时，再保存恢复后的配置。报告位于`artifacts/hardware/canboard-时间/`。
不要与主程序或其他占用同一盒子的程序同时运行。

## 开发与构建

安装 .NET 10 SDK 后在工程目录运行：

```powershell
dotnet build DepthControl.sln -c Release
dotnet test tests/DepthControl.Tests/DepthControl.Tests.csproj -c Release
dotnet publish src/DepthControl.Desktop/DepthControl.Desktop.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish/win-x64
```

也可执行 `tools/Build.ps1 -Publish`，或通过 `-Dotnet` 指定 SDK 的 `dotnet.exe`。
发布脚本附带中文说明、厂商SDK来源及硬件验收表，并生成ZIP。

配置默认保存在 `%LOCALAPPDATA%\DepthControl\config.json`。开发验证可用
`--profile <独立目录>` 隔离配置。运行时位置、在线、总开关及待执行命令不会保存。

## 工程结构

- `DepthControl.Core`：标定、持久化、CANopen协议和伺服控制调度。
- `DepthControl.Can`：GCAN原生接口及模拟设备。
- `DepthControl.Desktop`：中文WPF操作界面。
- `DepthControl.Tests`：计算、协议、传输及控制流程测试。

实际硬件验收请按 [验收表](docs/HARDWARE_ACCEPTANCE.md) 逐项记录。
本项目不修改原安卓工程。实测差异与最终停稳结果见 [硬件与EDS报告](docs/YZ_NODE12_HARDWARE_FINDINGS.md)。
