# Microsoft Visual C++ 2013 x64 运行库

`vcredist_x64.exe` 用于满足厂商 `ECanVci64.dll` 对 `MSVCR120.dll` 的依赖。**仅当目标电脑缺少该运行库或程序明确报缺 MSVCR120 时，才由使用者手动运行安装。** 已能正常加载盒子 DLL 的电脑无需为本项目重复安装；2015–2026 的 v14 运行库不能替代 2013 的这个依赖。

请从官方入口下载 x64 安装包。下表为开发时记录的安装包校验结果。GCAN 设备驱动仍须按厂商手册单独安装；此安装包不包含 GCAN 驱动。

| 校验项 | 结果 |
| --- | --- |
| 下载日期 | 2026-11-15 |
| 架构 / 版本 | x64 / 12.0.40664.0 |
| 文件长度 | 7,200,744 字节 |
| SHA-256 | `A4BBA7701E355AE29C403431F871A537897C363E215CAFE706615E270984F17C` |
| Authenticode 状态 | `Valid`（Windows `Get-AuthenticodeSignature` 实测） |
| 签名人 | `Microsoft Corporation` |
| 签名证书指纹 | `98ED99A67886D020C564923B7DF25E9AC019DF26` |
| 时间戳签名 | `Microsoft Time-Stamp Service` |

来源为 [Microsoft 官方最新运行库下载说明](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist?view=msvc-170#visual-studio-2013-vc-120-no-longer-supported)中 Visual Studio 2013 的 x64 条目，列出的最新可用版本为 12.0.40664.0。2013 属于微软已停止支持的旧版本，此处因未修改的厂商 DLL ABI 而保留。

官方入口：[VC++ 2013 x64 下载](https://aka.ms/highdpimfc2013x64enu)。本次实际解析下载地址：[微软 CDN 文件](https://download.visualstudio.microsoft.com/download/pr/10912041/cee5d6bca2ddbcd039da727bf4acb48a/vcredist_x64.exe)。安装包归 Microsoft 所有，使用和再分发应遵守微软原许可条款。

可在 PowerShell 中重新核验，不会执行安装程序：

```powershell
Get-FileHash -LiteralPath .\prerequisites\vcredist_x64.exe -Algorithm SHA256
Get-AuthenticodeSignature -LiteralPath .\prerequisites\vcredist_x64.exe |
    Select-Object Status, SignerCertificate, TimeStamperCertificate
Test-Path -LiteralPath "$env:WINDIR\System32\MSVCR120.dll"
```

不要从不明 DLL 下载站单独复制系统文件。本机只读开发检查已经发现 `C:\Windows\System32\MSVCR120.dll` 存在，因此没有安装该包。
