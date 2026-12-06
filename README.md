# TrayLink

TrayLink 是 Windows 10/11 通知区域的外设状态与控制工具。它使用 .NET 8、WPF、CommunityToolkit.Mvvm、Win32 Shell、Core Audio、PnP、HID 和 WinRT。

## 运行

1. 需要 Windows 10 2004（内部版本 19041）或更高版本。此处发布包面向 x64，依赖 .NET 8 Desktop Runtime。
2. 将发布包解压到一个固定目录，双击 TrayLink.exe。旁边的 DLL、JSON 和 Assets 文件夹需要随程序一起保留。
3. 在任务栏通知区域或 ^ 菜单中找到 TrayLink。右键任一 TrayLink 图标可打开总览、设置或开启「固定托盘图标」。
4. 固定引导会暂时显示总览和五个类别槽位。点击「打开任务栏设置」，展开「其他系统托盘图标」并打开全部 TrayLink 开关。在任务栏右键任一 TrayLink 图标并选择「完成固定引导」。各开启的槽位在有对应设备时显示于主托盘。移动程序目录或使用另一份 EXE 后可能需要重新固定。
5. 同类设备共用一个图标。悬停可以查看设备名称。点击打开浮窗，标题显示设备名称，使用下拉框或右键菜单切换该类别的设备。总览按类别逐项列出设备名称。Esc 或点击其他窗口可收起浮窗。

也可以在首次启动时带上参数进入固定引导。

~~~powershell
.\TrayLink.exe --pin-setup
~~~

## 外设与控制

- **USB** 使用真实的 PnP 设备树识别鼠标、键盘、手柄、USB 音频、存储和其他设备。内置键盘和触摸板会被过滤。外设优先使用系统和 USB 总线报告的产品名。USB 存储可以在其设备面板中发起 Windows 安全弹出，失败时会显示系统否决信息。
- **模拟音频** 只显示驱动报告为物理模拟插孔、支持插入检测且已插入的输出。可显示位置与驱动报告的插孔颜色。音量和静音使用 Core Audio。切换默认播放设备调整控制台与多媒体角色，通信用角色由 Windows 单独管理。该操作依赖 Windows 的 IPolicyConfig 兼容接口。
- **蓝牙** 只展示已配对且 Windows 报告为连接的设备。经典蓝牙通过系统 PnP 电量属性读取，BLE 尝试标准 Battery Service。连接时读取电量，对连接中的设备每两分钟尝试刷新。无可用电量时省略百分比。成功匹配活动播放端点时提供音频快捷控制。
- **2.4G** 内置指纹按 VID/PID 匹配。在设备浮窗右键菜单或「设置 → 设备」中可手动标记某个 USB 实例、选择图标、重命名或恢复自动识别。标记保存在 %AppData%\TrayLink\user_devices.json。普通接收器按 USB 接入状态展示。接收器未上报无线链路状态时，关闭外设本体后图标可能继续显示。
- **鼠标** 普通鼠标提供系统指针速度 1–20 和「提高指针精确度」，这是当前用户的全局 Windows 设置。中键默认循环预设。已读出硬件 DPI 的设备会显示硬件模式，支持的档位、回报率和电量按设备返回结果展示。修改硬件参数前在设置中开启权限。音频槽位默认中键切换静音。
- **设置** 可配置登录后运行、总览常驻、各类别槽位、中键操作和指针速度预设。日志位于 %AppData%\TrayLink\traylink.log，可以在设置窗口查看和导出。

## 硬件协议适配

- 内置 Logitech HID++ 参考驱动开放给 G304/G305 LIGHTSPEED 接收器候选接口（046D:C53F，vendor page FF00，usage 0001/0002）。驱动通过 Root 查询 0x1000、0x1004、0x2201、0x8060，依据可用特性收窄 UI 操作。发送前核对 PnP 归属、VID/PID、Usage Page、Usage 和输入输出 Report ID。修改前重新读取设备类型与合法取值，修改后回读。Unifying、Bolt 和其他 LIGHTSPEED 接收器在库中的指纹用于归类。
- 自定义协议使用 Assets/hid_rules.example.json。复制为 %AppData%\TrayLink\hid_rules.json，填写已核实的身份、Report 字节、应答前缀以及解析偏移后重新启动 TrayLink。Report 的首字节是 Report ID。偏移从原始 Report 的第 0 字节开始。DPI 和回报率使用 16 位数值，电量使用 1 字节百分比。写入需要规则的 allowWrites 和应用设置同时开启，支持集合必须来自设备协议资料或实际设备。随包样例处于禁用状态。
- HID 访问被厂商工具独占、设备未应答或固件不具备相关特性时，可用功能取决于设备返回值。未取得硬件 DPI 时自动使用系统灵敏度模式。

## 从源码构建

安装 .NET 8 SDK。在 TrayLink.sln 所在目录运行以下命令。

~~~powershell
dotnet build .\TrayLink.sln -c Release
dotnet publish .\src\TrayLink\TrayLink.csproj -c Release --no-self-contained -o .\publish\TrayLink
~~~

本机另有独立安装的 SDK，可在默认 PATH 没有 SDK 时调用。

~~~powershell
& "$env:LOCALAPPDATA\TrayLinkBuildSdk\dotnet.exe" build .\TrayLink.sln -c Release
~~~

服务层包含 USB、音频、蓝牙和 HID 探测与控制。设备聚合结果由视图模型供托盘和浮窗使用。Shell 图标、窗口定位和原生资源生命周期在独立的托盘及互操作层维护。

## 本机验证结果

四个阶段的 Release 构建均为 0 警告、0 错误。使用 Windows 构建 26300 的 150% 缩放环境验证了六个 GUID 槽位、单实例、鼠标浮窗打开与退出、活动音频端点枚举、USB 枚举、设置窗口、指针速度中键切换与恢复、2.4G 标记和重启持久化。18 次浮窗开关过程中，在第 1、9、18 次采样均为 26 个 GDI 句柄。

发布版在初次打开交互窗之前的稳态样本为 110.4 MiB 工作集、53.8 MiB 私有提交量，6 秒内进程 CPU 时间增量为 0 ms。工作集超过 50 MB 目标。实际的 USB 安全弹出、物理音频插拔与控制、蓝牙电量、真实 HID 写入以及多屏任务栏仍需相应实物验证。

## 实机复核

- 用同一个 EXE 重新启动，确认已固定的槽位仍可见。插拔设备时确认对应槽位增减，再测试同类多设备和总览兜底。
- 在不同 DPI 的两台显示器上测试浮窗贴靠与工作区边界。Windows 10 可移动任务栏时分别测试各边。系统支持 DWM 系统背景时使用亚克力，其他情况下使用纯色窗口。
- 用带插入检测的声卡测试前后插孔、外部音量变化与切换默认端点。用空闲 U 盘测试安全弹出与 Windows 的占用提示。
- 用一台经典蓝牙设备和一台实现标准电量服务的 BLE 外设测试连接、断开与电量。硬件 DPI 适配需要在白名单型号和固件上验证。

## 接口参考

- [Windows 通知区域与 GUID 槽位](https://learn.microsoft.com/en-us/windows/win32/shell/notification-area)
- [Windows 插孔检测与能力位](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/jack-description-property)
- [Windows 蓝牙设备容器](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/container-ids-for-bluetooth-devices)
- [Logitech HID++ 2.0](https://github.com/Logitech/cpg-docs/tree/master/hidpp20)
- [HID++ 可调 DPI 和回报率实现参考](https://github.com/libratbag/libratbag/blob/master/src/hidpp20.c)

