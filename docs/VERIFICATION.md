# Windows 播深控制验证记录

## 1.5.1 处方播深验证范围

按计划验证时运行 `./tools/Build.ps1 -VerifyPrescription -Publish`。五组测试依次检查离线图层、定位与几何补偿、作业决策与回放、模拟伺服、桌面参数与记录。任一组失败、跳过或未发现用例都会停止，只有全部通过才执行全量回归、WPF 模拟操作和打包。发布包的 `verification/stage-1.trx` 至 `stage-5.trx` 保存各组结果。

另将 ZIP 解压至独立目录，使用不同的 `--profile` 配合 `--simulate`，分别执行 `--render-preview`、`--render-preview` 加 `--preview-min-size` 和 `--smoke-test`，各自指定新的输出目录。核对两张 `06-prescription.png`、模拟作业截图与 `result.json`。投影上下文禁止从网络下载资源，冒烟流程从解压目录加载中文字段的双区样图，检查预览无位置命令、作业往返 30 → 50 → 30 mm、跨页反馈及全停后不续发。第六阶段台架与田间试验独立留证。

运行 `tools/Build.ps1 -Publish` 时依次执行 Release 构建、自动测试和隔离配置目录的 WPF 模拟检查。按运行时间查找 `artifacts/verification/1.5.1/<时间>/`，核对 `test-results/all-tests.trx` 和 `ui-smoke/result.json`。相应发布包的 `verification/` 内含 `all-tests.trx` 和 `ui-smoke/`。下表列出应检查的行为，各次执行结果以对应记录为准。

| 验证项 | 核对要点 |
| --- | --- |
| 面图层 | 核对 mm 与 cm、坐标转换、缺失 .prj 提示、无效图斑、孔洞、共边与重叠冲突。 |
| GNSS | 检查分包与粘包、校验和、经纬度半球、节到 km/h、无效定位、重复和逆序时间、跨日、模拟往返和回放取消。 |
| 处方决策 | 以前后偏移 -1.5 m、向东 7.2 km/h、滞后 1 s 为例，查图点应位于天线以东 0.5 m。检查超时、低速、出界保持及恢复后的重新确认。 |
| 设备隔离 | 预览不下发。正式控制要求总开关和独立启动。模拟轨迹、回放不能驱动物理电机。停止或故障后旧任务不能继续下发。 |
| 界面和记录 | 依[使用说明第 8 节](USER_GUIDE.md#8-处方播深)预览演示图并在模拟设备上作业，核对 30/50 mm、反馈、停止和再次开始。检查 CAN、处方、原始定位三个文件以及同名保护。 |

### ArcGIS 原图专项

完整工作区中的 `docs/DepthMap/Export_Output.shp` 及配套文件用于原图验证。缺少该文件时，自动化测试使用小型参考图层，不能据此认定原图通过。原图测试按上述五个阶段分别覆盖全图中心点及独立反算点、WGS84 模拟定轨与校正方向、7.2 km/h 和 100 ms 间隔的 RMC 往返决策、模拟 ID 11 伺服及未核对时的实机启动限制、记录字段与配置。

发布后可从项目根目录执行以下 PowerShell 命令。专项程序需要指定的 1620 图斑原图和全新的隔离配置目录，使用模拟 CAN，不打开串口。原图和含现场坐标的专项日志只留在本地。

```powershell
$run = Join-Path $PWD ("artifacts/verification/1.5.1/field-" + [guid]::NewGuid().ToString('N'))
$map = (Resolve-Path 'docs/DepthMap/Export_Output.shp').Path
& .\artifacts\DepthControl-1.5.1-win-x64\DepthControl.exe --simulate --profile "$run/profile" --smoke-test "$run/results" --depth-map "$map" | Out-Null
Get-Content "$run/results/result.json" -Raw -Encoding UTF8 | ConvertFrom-Json
```

核对 `passed`、两张 `depth-map-*.png`、CAN CSV、处方 CSV 和 NMEA。桌面专项按 36 km/h 加速演练，100 ms 一帧，前后、左右和滞后均为 0，连续确认 2 帧。单程应依次到达 25、50、75、100、50 mm，末端无处方区保持 50 mm。模拟速度只用于缩短软件验证时间。

本轮软件验证不涉及真实串口、CAN 或机械运动。接收机输出、控制响应、真实播深与停机效果需按[硬件验收表](HARDWARE_ACCEPTANCE.md)实测。以下保留历史版本记录，尤其是早期的 15 秒定位超时和多路试验，不作为 1.5.1 的运行规则或实测结果。

## 历史验证记录（2026-11-15，Windows 1.0.1）

## 已完成

环境：Windows 10 x64，.NET SDK 10.0.404；发布运行时10.0.15。

| 项目 | 证据与结果 |
| --- | --- |
| Release构建 | `tools/Build.ps1 -Publish`；0错误、0警告 |
| 自动测试 | 87/87通过，0跳过；`artifacts/test-results/all-tests.trx` |
| 应用级流程 | 真实WPF事件处理/绑定 + Core + 模拟CAN，11项检查通过；`artifacts/ui-smoke/result.json` |
| 发布EXE | 直接运行自包含 `DepthControl.exe`，同一11项流程通过；`artifacts/packaged-ui-smoke/result.json` |
| 布局 | 4页WPF视觉树渲染，图像位于 `artifacts/previews/`；连接和标定状态另有模拟图像 |
| 只读板卡 | GCAN双通道识别成功；DLL来源/ABI/哈希见 `GCAN_SDK.md` |
| 只听通道 | CAN1、500 kbit/s，3秒0帧，正常打开/断开；`artifacts/hardware-listen.json` |
| 实机通信与EDS | CAN1、500 kbit/s、Node12，身份817/1/256、Serial567；104个已定义数字对象扫描，95位宽一致、6位宽不符、3静默 |
| 实机控制 | 30 RPM空载，修复后六项控制用例全通过；`artifacts/hardware/live-exercise-fixed-node12` |
| 发布包实机控制 | 发布MotorBench.exe同样六项全通过；`artifacts/hardware/published-exercise-node12` |
| 最终状态 | `published-final-status-node12/status.json`；目标速度0、位置范围1脉冲，原模式/速度/加速度读回恢复 |

11项应用级检查包括：8路在线且连接不动、编辑/开启总开关不动、本路下发及重复目标、8路批量下发、停止后旧批次不续发、快速释放点动、空格点动移焦停止、其他控件松开空格的窗口兜底、标定点变化使拟合作废及重算保存、结束标定并断开、更新映射/备注/启用后保存标定保留最新行身份。

自动测试还覆盖：安卓JSON互迁、Float精度边界、反向限位、Int32边界、配置损坏保护、SDO匹配/Abort、驱动ABI、20ms节拍、冷启动初始化、可抢占停止、15秒定位超时、反馈中断及重连不重放。测试与模拟不能代替机构测量。

## 本轮审计补修证据

- 移焦停止：修复前 `artifacts/audit-ui-baseline/result.json` 在“keyboard focus loss stops jog”超时；修复后实际WPF路由事件流程通过。
- 行身份保护：修复前 `artifacts/audit-ui-identity-baseline/result.json` 在保存标定保留最新行身份断言失败；修复后通过。
- 节点重启：修复前 `artifacts/audit-bootup-baseline/bootup-baseline-confirmed.trx` 3项失败；修复后 `artifacts/audit-bootup-fixed/bootup-fixed.trx` 3项通过，并纳入77项全套测试。覆盖Boot-up关闭总开关/取消旧队列、后续手动定向NMT与初始化、离线恢复不复用旧缓存。
- 真机首次发现旧StopAll仅QuickStop/Shutdown未停车。1.0.1改为Halt、零速和模式读回确认后再清Halt，速度/位置运动中的全部停止及重新开启不续跑均复测通过。新增4项确认失败不清Halt的回归，以及6项反映实测固件行为的模拟器用例。
- 默认定位改为Bit4Edge；旧配置保留原选择。完整回放的两种初态下旧安卓序列均未位移，Bit4沿均到位。完整失败/修复证据见 [真机与EDS报告](YZ_NODE12_HARDWARE_FINDINGS.md)。

## 实际限制

表内0帧是早期未接电机时的历史记录。用户随后接入无执行机构的伺服并授权运行，已完成真实NMT、SDO、定位、双向点动与停车测试。结论限定本台电机、30 RPM空载；合成“深度”只验证软件路径，不代表真实毫米。

Windows Computer Use捕获接口多次返回 `window capture timed out` / `FrameArrived timed out`；改以真实WPF渲染和应用级事件流程验证。没有声称完成鼠标逐项点击或实际触摸屏操作验收。

原安卓Kotlin/Gradle与原EDS未修改，仅补充现场记录第8节，因此没有运行Gradle构建或Android测试。电脑端不依赖Android、ArcGIS或串口桥库。

本次空载伺服控制验证与EDS排查已完成。实际执行机构的机械方向/行程、播深精度、带载或2000 RPM停车效果、反馈/USB中断的设备侧结果及多路长期运行尚未验收，按 `HARDWARE_ACCEPTANCE.md` 单独记录；不以本次空载结果替代。
