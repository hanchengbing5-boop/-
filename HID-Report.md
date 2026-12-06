# TrayLink HID 只读探查

现场设备使用 Windows HID 预解析数据枚举。句柄的访问权限为零，探查只读取描述符元数据和产品字符串。长度为 Windows 报告的最大缓冲区长度，包含报告 ID 字节。表中的 “0” 表示此集合没有该类报告，“00” 表示未编号的报告。十六进制报告 ID 写在字节数之后。

- **373B:1152** 是 ATK A98 Pro 键盘。系统同时枚举到标准键盘集合和一个标准鼠标集合。TrayLink 按键盘归类。
- **373B:1204** 是 ATK N9 Ultra 耳机接收器。两个 HID 集合用于厂商和媒体控制，Windows USB 音频端点另列。TrayLink 按音频归类。
- **24AE:1413** 与 **24AE:4827** 均有标准鼠标、标准键盘和多个厂商集合。4827 经用户确认只连接鼠标，两个接收器都按 2.4G 鼠标归类。未找到可核实且匹配这两个 PID 的电量或硬件 DPI 读写协议。TrayLink 为这两只鼠标提供系统灵敏度模式。
- **373B:10C9** 曾在本机枚举到 8 个集合，厂商字符串为 Compx，产品字符串为 NK mouse NANO dongle。公开资料支持归为 CompX HID / NearLink 接收器，同 PID 有电量实测报告。具体无线 MCU 料号与当前配对鼠标型号不能从描述符确认。匹配 ATK A9 SE 时，产品手册记录支持软件硬件 DPI 调节。本次复测该接收器未连接，没有实测电量和 DPI 写入。 [现场 PID 的电量记录](https://github.com/ferloom/Wireless-Device-Battery-Monitor) [ATK A9 SE 手册](https://device.report/m/779c836438fa696cff8458365fc1e7180643a4f43f19b1dcb55f0df52ba5e22e_optim.pdf#page=3)

## 373B:1152 · ATK A98 Pro

| 顶层集合 | UsagePage / Usage | Input | Output | Feature |
| --- | --- | ---: | ---: | ---: |
| MI_00 | 0001 / 0006 | 9 / 00 | 2 / 00 | 0 |
| MI_01 | 0001 / 0002 | 6 / 00 | 0 | 0 |
| MI_02&Col01 | 000C / 0001 | 3 / 01 | 0 | 0 |
| MI_02&Col02 | 0001 / 0080 | 2 / 02 | 0 | 0 |
| MI_02&Col03 | 0001 / 0006 | 16 / 03 | 0 | 0 |
| MI_02&Col04 | 0001 / 000E | 9 / 06 | 0 | 0 |
| MI_02&Col05 | FFFF / 0001 | 4 / 05 | 0 | 0 |
| MI_03 | FF60 / 0061 | 33 / 00 | 33 / 00 | 0 |
| MI_04 | FF59 / 0061 | 65 / 00 | 65 / 00 | 0 |

## 373B:1204 · ATK N9 Ultra dongle

| 顶层集合 | UsagePage / Usage | Input | Output | Feature |
| --- | --- | ---: | ---: | ---: |
| MI_03 | FF02 / 0002 | 65 / 00 | 65 / 00 | 0 |
| MI_04 | 000C / 0001 | 3 / 00 | 0 | 0 |

## 24AE:1413 · Rapoo Gaming Device

| 顶层集合 | UsagePage / Usage | Input | Output | Feature |
| --- | --- | ---: | ---: | ---: |
| MI_00 | 0001 / 0002 | 8 / 01 | 0 | 0 |
| MI_01&Col01 | 0001 / 0006 | 9 / 02 | 2 / 02 | 0 |
| MI_01&Col02 | 0001 / 0006 | 19 / 03 | 0 | 0 |
| MI_01&Col03 | 000C / 0001 | 3 / 05 | 0 | 0 |
| MI_01&Col04 | 0001 / 0080 | 2 / 04 | 0 | 0 |
| MI_01&Col05 | FF00 / 000E | 33 / 06 | 33 / 06 | 0 |
| MI_01&Col06 | FF00 / 000F | 0 | 0 | 33 / 08 |
| MI_01&Col07 | FF00 / 0010 | 0 | 0 | 33 / 09 |
| MI_01&Col08 | FF00 / 0011 | 32 / 0B | 32 / 0B | 0 |
| MI_01&Col09 | FF00 / 0002 | 19 / 07 | 19 / 07 | 0 |
| MI_01&Col0A | FF00 / 0012 | 24 / 0C | 24 / 0C | 0 |
| MI_02 | FF00 / 0001 | 513 / 00 | 513 / 00 | 0 |

## 24AE:4827 · Rapoo 2.4G Wireless Device

| 顶层集合 | UsagePage / Usage | Input | Output | Feature |
| --- | --- | ---: | ---: | ---: |
| MI_00 | 0001 / 0002 | 8 / 00 | 0 | 0 |
| MI_01&Col01 | 0001 / 0006 | 9 / 0B | 2 / 0B | 0 |
| MI_01&Col02 | 0001 / 0006 | 13 / 09 | 0 | 0 |
| MI_02&Col01 | 000C / 0001 | 3 / 03 | 0 | 0 |
| MI_02&Col02 | 0001 / 0080 | 2 / 02 | 0 | 0 |
| MI_02&Col03 | FF00 / 0002 | 2 / BC | 2 / BC | 0 |
| MI_02&Col04 | FF00 / 000E | 32 / BA | 32 / BA | 0 |
| MI_02&Col05 | FF00 / 000F | 0 | 0 | 33 / 08 |
| MI_03 | FFEF / 0000 | 64 / 05 | 64 / 05 | 64 / 05 |

## 373B:10C9 · NK mouse NANO dongle（此前本机快照）

| 顶层集合 | UsagePage / Usage | Input 字节 | Output 字节 | Feature 字节 |
| --- | --- | ---: | ---: | ---: |
| MI_00 | 0001 / 0006 | 9 | 2 | 0 |
| MI_01&Col01 | 000C / 0001 | 3 | 0 | 0 |
| MI_01&Col02 | 0001 / 0080 | 2 | 0 | 0 |
| MI_01&Col03 | 0001 / 0006 | 21 | 0 | 0 |
| MI_01&Col04 | FF02 / 0002 | 20 | 20 | 0 |
| MI_01&Col05 | FF02 / 0002 | 17 | 17 | 0 |
| MI_01&Col06 | FF04 / 0002 | 0 | 0 | 8 |
| MI_02 | 0001 / 0002 | 8 | 0 | 0 |

~~~powershell
.\tools\Read-HidCollections.ps1 -VidPid 373B:1152,373B:1204,24AE:1413,24AE:4827,373B:10C9 | Format-List
~~~
