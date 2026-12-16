# KaMusic.iOS

使用 macOS、Xcode、.NET 10 SDK 和 iOS workload。在仓库根目录执行以下命令。

## Apple Silicon 模拟器

```bash
dotnet workload install ios
./tools/fetch-bass-ios.sh
./tools/fetch-bass-ios.sh --check
dotnet build src/Apps/KaMusic.iOS -r iossimulator-arm64
# 先启动一台模拟器
xcrun simctl install booted src/Apps/KaMusic.iOS/bin/Debug/net10.0-ios/iossimulator-arm64/KaMusic.iOS.app
xcrun simctl launch --console booted com.kamusic.ios
```

优先选择与 workload 匹配的 Xcode。若使用 .NET iOS 27.2 和 Xcode 27.3，可在上面的 build 命令末尾添加 `-p:ValidateXcodeVersion=false`。打包脚本仅对这个组合自动跳过版本检查。

## 真机无签 IPA

```bash
BUILD_VERSION=v5.0.4 ./tools/package-ios-ipa.sh
BUILD_VERSION=5.0.4-preview.1 ./tools/package-ios-ipa.sh ./artifacts/ios/preview.ipa
```

默认产物为 `artifacts/ios/KaMusic-ios-arm64-unsigned.ipa`。安装工具需自行处理签名。版本号支持前导 v 和预发布后缀，系统显示版本只保留数字，CI 构建号取自 GitHub Actions 运行编号。

## 运行时

iOS 宿主启用 Mono 解释器。Avalonia 12.2 的泛型 XAML 绑定在纯 AOT 下可能缺少实例化方法，混合模式下也可能在切换到解释器时崩溃。更改解释器配置时，请先清理 iOS 宿主的旧构建输出，避免沿用不匹配的程序集。

## 数据和播放

- 登录态随私有数据库存放在 `Library/Application Support/KaMusic`，依赖系统数据保护，不额外使用 Keychain 或加密登录字段。重签安装时请保留原应用标识与数据容器。
- 在文件选择器中选取音频或目录后，应用会复制音频到沙盒。刷新歌单只扫描已导入的副本。外部目录新增文件后需再次导入。
- 横屏提供经典和 Pendolo 两种主题。依赖 OpenGL 的 Silk 特效在 iOS 上回退到经典主题。
- 启动日志在 `Library/Caches/KaMusic/logs`。检查 BASS 版本、初始化状态和音频设备编号。真机回归应覆盖熄屏连续播放、控制中心拖动进度、耳机拔出、蓝牙断开和通话中断。
