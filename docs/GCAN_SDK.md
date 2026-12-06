# GCAN USB-CAN 2C 原生接口

程序面向 Windows x64，使用厂商原生 `ECanVci64.dll`，不是 ZLG 的 `ControlCAN.dll/VCI_*` 接口。厂商将设备系列称为 USBCAN-II C / C+。两路物理 CAN 口在程序中对应通道 0、1；默认设备索引 0、500 kbit/s，实际波特率应与电机一致。

## 官方来源与文件

- [用户提供的资料入口](https://www.gcan.com.cn/3d05/9168/efb9/fed1)
- [USBCAN-II C/C+ 用户手册](https://www.gcan.com.cn/3d05/222b/969a/8b30)
- [官方原生 API 说明](https://www.gcan.com.cn/3d05/9168/82da/d78c/c32a)
- [官方二次开发 DLL 下载页](https://www.gcan.com.cn/3d05/222b/fb1d/f582/3816)
- [官方 C# x64 示例](https://www.gcan.com.cn/3d05/222b/fb1d/f582/c3e8)
- [II C 驱动安装说明](https://www.gcan.com.cn/3d05/2129/78a5/d3e1)

连接真机前，从官方二次开发 DLL 下载页取得 ZIP，将其中 64 位目录的
`ECanVci64.dll` 与 `CHUSBDLL64.dll` 放入项目的 `native/gcan/win-x64/` 后构建，
或将两文件放在已构建的应用程序旁。设备驱动按上面的厂商安装说明准备。
下表记录 2026-11-15 验证所用的厂商文件哈希。

| 文件 | SHA-256 |
| --- | --- |
| ECanVci64.dll | `96A27B9AF0091215A3572378E8B605EA727B393BC5EB71401EB94D941A3646BF` |
| CHUSBDLL64.dll | `8462A24DC1998241BC17FCC2535CEE4D7C35F236D18E5B86B9573C7A207B5976` |
| source/official-dll.zip | `BFE2FCC9BEC9546155EF585658A6266738E94335D4F7C9EBBBBFE1B478A375B4` |
| source/official-csharp-x64.zip | `F19DE4A8F9FAFCF66332E899B5B49AA4241F6DC4286BCA530A1D36D3EB67927E` |

DLL 原始附件：[二次开发 DLL ZIP](https://saas.bk-cdn01.com/t/ff1c8970-81ce-4c25-92e0-17a460ccd266/u/fc01b3d4-3ff9-4481-b648-cf97cc6f6d3e/1702003763497/%E2%91%A3%E4%BA%8C%E6%AC%A1%E5%BC%80%E5%8F%91DLL.zip)、[C# x64 ZIP](https://saas.bk-cdn01.com/t/ff1c8970-81ce-4c25-92e0-17a460ccd266/u/fc01b3d4-3ff9-4481-b648-cf97cc6f6d3e/1702003800636/C%23%20%E4%BE%8B%E5%AD%90_x64.zip)。

## 依赖、ABI 与运行方式

静态解析确认两 DLL 的 PE Machine 均为 AMD64 `0x8664`。`ECanVci64.dll` 导入 `KERNEL32.dll`、`MSVCR120.dll`、`CHUSBDLL64.DLL`，因此目标机需要厂商 GCAN 驱动和 **Microsoft Visual C++ 2013 x64 Runtime**。本次开发机的 `C:\Windows\System32\msvcr120.dll` 已存在；开发过程没有安装或更新硬件驱动。

原生库入口使用 `__stdcall`。SDK 头文件和真实导出确认入口为 `OpenDevice`、`CloseDevice`、`InitCAN`、`StartCAN`、`ResetCAN`、`ReadBoardInfo`、`ReadErrInfo`、`ReadCANStatus`、`Transmit`、`Receive`，没有 `VCI_` 前缀。DWORD/UINT/ULONG 为 32 位。自然对齐下 `CAN_OBJ=24`、`INIT_CONFIG=16`、`BOARD_INFO=80` 字节；程序启动连接时校验。

每次 SDK 调用经全局信号量串行化。后台接收采用批量零等待 `Receive(...,256,0)`，不会用无限等待阻挡停止；校验实际返回帧数、DLC 和 `0xFFFFFFFF` 错误。`StartCAN` 后等待至少 10 ms 才允许发送。`ListenOnly=true` 时驱动只听并且软件层拒绝发送。连接动作不发送 NMT、SDO 或运动指令，控制器需在明确操作时发命令。

厂商 DLL 在本机把 `BOARD_INFO.can_Num` 返回为 ASCII `'2'`（0x32），程序同时支持二进制数字和 ASCII 数字，避免把双通道错误显示为 50 路。

## 无运动核验

运行 `powershell -File tools/Inspect-Gcan.ps1` 只检查文件架构、哈希、结构尺寸和导出。附加 `-ReadBoardInfo` 只调用 `OpenDevice(4,index,0) → ReadBoardInfo → CloseDevice`，不会初始化 CAN 通道，也不会调用发送入口。

2026-11-15 本机只读实机结果：打开和读板成功，硬件类型 `USB31`，序列号 `[redacted]`，通道数 2（原始字节 50），驱动版本 0x0100。未运行 InitCAN、StartCAN、NMT、SDO 或运动下发；此结果证明 SDK/驱动能识别盒子，不证明电机通信和机械运动已验收。

随后使用 `DepthControl.Diagnostics.exe listen 3 0 0 500000` 完成只听核验：
以 ListenOnly 模式初始化并启动 CAN1，监听3秒后正常断开，收到0帧。
报告为 `artifacts/hardware-listen.json`。此操作没有调用任何发送入口，未发送 NMT/SDO/运动报文。
它证明通道可以打开，不证明已有电机或外部总线通信正常。

## 模拟后端

`SimulatedCanTransport` 不加载任何硬件 DLL，模拟节点 11–18、expedited SDO 读写与 abort、6084 静默、心跳、TPDO1/3、加减速运动。1.0.1按本次Node12实测改为只在bit4上升沿定位；000B/0006/0007不单独取消已使能运动，Halt可停止，零速与模式确认后才允许解除Halt。606C的SDO返回I16（约0.1 rpm），TPDO3速度为I32（约1 rpm）。模拟编码器设为每转10000脉冲，仅供界面和流程测试，不用于推导真实标定参数。

2026-11-15后续已接电机并完成真实控制/EDS扫描，不再处于盒子空载阶段。最新证据见`YZ_NODE12_HARDWARE_FINDINGS.md`；以上只读/只听0帧保留为早期历史记录。

测试可用 `SetNodeOnline`、`SetNodeFault`、`InjectDisconnect` 注入故障；断开后拒绝发送，重连不会恢复使能。模拟断开会冻结模拟运动；真实 USB 脱落后，电机是否停止取决于驱动器配置和物理停机回路，应用不能保证停机报文已送达。
