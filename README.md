# 轻译 · QingYi

用 Gemini 翻译 Windows 桌面上的文字和截图。读论文时可以随手划词，只有在选区内点右键才会发起翻译。

[下载 Windows x64 版](https://github.com/Xingzhehu/QingYi/releases/latest/download/QingYi.exe) · [版本记录](https://github.com/Xingzhehu/QingYi/releases) · [使用说明](使用说明.md)

<img src="docs/translation.png" width="410" alt="轻译浮窗展示英文单词 serendipity 的中文释义">

## 开始使用

1. 在 Windows 10 或 11 x64 上运行 `QingYi.exe`，需要 .NET Framework 4.8。
2. 在 [Google AI Studio](https://aistudio.google.com/apikey) 创建自己的 API 密钥，填入轻译，选择可用的模型并测试连接。
3. 点击「保存并在后台运行」。之后可通过系统托盘图标打开设置，查看用量和费用估算。

| 操作 | 功能 |
| --- | --- |
| 划词或双击选词，再点右键 | 翻译选中文字，结果显示在鼠标旁 |
| Shift + 右键 | 打开原软件的右键菜单 |
| Ctrl + Alt + T | 手动取词 |
| Ctrl + Alt + S | 框选截图翻译，适用于扫描件或无法复制的 PDF |

快捷键发生冲突时，以设置页显示的组合为准。

## 数据和费用

轻译会把需要翻译的文字或框选图像直接发送给 Google Gemini API。密钥由 Windows 在本机加密保存。API 调用可能产生费用，软件内的金额是本地估算。

右键取词通过当前软件复制选区，读取后恢复原剪贴板。Windows 剪贴板历史或第三方工具仍可能记录临时复制的文字。

## 从源码构建

在 Windows 上打开 PowerShell，进入项目根目录。若同目录的轻译正在运行，先从系统托盘退出。

```powershell
.\build.ps1 -Test
.\build.ps1
```

测试使用模拟网络响应，无需 API 密钥。构建完成后可在项目根目录找到 `轻译.exe`。
