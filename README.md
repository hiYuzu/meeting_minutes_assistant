# 会议纪要助手

适用于 Windows 10 2004 或更新版本的 x64 电脑。发布版自带 .NET 运行时，双击打开。

## 使用

软件启动后显示置顶悬浮窗。鼠标悬停可开始或停止录音。录音时，悬浮窗的声纹随麦克风和电脑播放音量变化，右键菜单可暂停、继续录音或打开主界面。主界面点 × 可收回悬浮窗。要退出软件，在悬浮窗上右键选择「退出会议纪要助手」。

1. 在「设置」中填写 DeepSeek 开放平台 API Key。可同时设置 Word 纪要目录。
2. 新建会议，可填写会议主题。录音区默认使用 Windows 播放设备和麦克风，需要调整时展开「选择设备」。
3. 点击「开始录音」。界面会显示两路音量和录音时长，每段转写返回后会显示时间范围和音源。点击「暂停录音」可暂停采集和计时，再点击「继续录音」接着录。
4. 点击「结束并生成」。录音区显示剩余待转写段数和纪要生成进度。保存后，同一处可以打开 Word，并查看收尾转写和纪要生成各用了多久。

在「设置」中的「会议软件程序路径」选择会议软件的 `.exe` 文件并保存。下次启动会议纪要助手时会一并打开所选软件。清空路径后可关闭联动。

「录音文件独立保存」默认关闭。开启后，每场新录音会保留一份双声道 WAV，左声道为电脑播放，右声道为麦克风。暂停时段会从音频时间轴中跳过。结束后可在该场会议记录中点击「打开录音」。

「实时总结」默认开启。软件约每 20 秒划分一个阶段，优先选择两路音频共同的静音处，持续发言时最多约 24 秒切分。阶段结束后留约 20 秒等待转写，DeepSeek 根据该段和前后内容给出总结，转写补齐或内容更正时可以修订已有总结。关闭选项后，已有总结的会议仍显示「实时总结」页签。生成的 Word 只包含最终纪要和会议信息。

已有录音时，可将 WAV、MP3、M4A、AAC、FLAC 或 WMA 文件拖入主窗口，也可在「新会议」中点击「导入录音」。拖入的每个文件以文件名建立一场会议，应用在后台依次转写并生成 Word 纪要。处理过程中可继续使用当前页面，并在左侧会议记录查看进度。原始录音保留在原位置。

「我」对应麦克风，「电脑播放」对应所选播放设备的声音。时间范围对应音频片段。播放音源可能包含多位发言人，片段时间也可能重叠。录音期间如更换设备，请在下次录音前重新选择。

如果处理未完成，可在左侧打开该场会议并点击「继续处理」。已成功保存的转写会直接复用，待转写的音频从本机接续上传。处理失败时，可在应用内查看已有转写和处理状态。关闭软件时可暂存进行中的会议。

仍有录音待转写时，可点击「用现有转写生成」。应用内和 Word 中的部分纪要会列出未纳入的录音时段和音源。待转写音频仍可通过「继续处理」补转，补齐后会重新生成完整纪要。

在左侧选中一场会议，可以重命名或删除。重命名会更新对应的 Word 文件名。确认删除后，本机保存的录音、转写、总结和 Word 文档会一并删除。

## 数据位置

| 内容 | 默认位置 |
| --- | --- |
| 每场会议的 Word 文档 | Windows「文档」下的 `会议纪要` 文件夹，可在设置中更改新会议的保存位置 |
| 配置及加密后的 API Key | `%LOCALAPPDATA%\MeetingMinutesAssistant\settings.json` |
| 会议历史、转写、总结和待转写音频 | `%LOCALAPPDATA%\MeetingMinutesAssistant\meetings\` |
| 独立保存的录音 | 对应的本地会议目录中的 `recording.wav` |

API Key 由当前 Windows 用户的 DPAPI 加密。录音片段发给 DeepSeek 语音识别接口，转写文本发给 DeepSeek 生成总结和纪要。转写结果写入本机后，软件会清理临时分段 WAV。文件被占用时，启动或重新读取该会议会重试清理。软件异常退出时留下的未完成导入分段会在下次启动时清理。 [DeepSeek 语音识别](https://api-docs.deepseek.com/zh-cn/guides/asr/)

两个接口共用设置中的 Key。纪要请求使用 `deepseek-flash`（DeepSeek V4.1 Flash），显式开启思考模式并设置 `reasoning_effort` 为 `max`。 [模型说明](https://api-docs.deepseek.com/zh-cn/quick_start/pricing/) [思考模式](https://api-docs.deepseek.com/zh-cn/guides/thinking_mode/)

## 编译和发布

使用 .NET 10 SDK，在项目根目录构建或打包。

```powershell
dotnet build .\MeetingMinutesAssistant.csproj -c Release
dotnet publish .\MeetingMinutesAssistant.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o .\publish\win-x64
```
