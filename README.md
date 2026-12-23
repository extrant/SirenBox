<p align="center">
  <img src="SirenBox/images/icon.png" width="128" alt="SirenBox">
</p>

# SirenBox

把各种好玩的小功能装进一个盒子的 Dalamud 插件（FFXIV 国服）。每个模块都能单独开关，也能弹出成独立的小窗口。

## 功能

- **金碟街机**：发包完成抓球机、重击伽美什、强袭水晶塔、怪物投篮；孤树无援、矿脉探索求解。
- **自动跳跳乐**：读出全部奖牌、规划路线并自动跳完，可在机遇开放时自动报名。说明见 [docs/自动跳跳乐.md](docs/自动跳跳乐.md)。
- **旅馆玩具箱**：数字推盘最短解、神经衰弱全图提示，都能自动完成；便宜迷宫全图和最短路线，交涉术选卡提示。

金碟成就相关的整理见 [docs/金碟成就与定位.md](docs/金碟成就与定位.md)。

## 安装

1. 在游戏里输入 `/xlsettings`，打开“测试版”页。
2. 在“自定义插件仓库”里加入下面的地址并保存：

   ```
   https://raw.githubusercontent.com/extrant/DalamudPlugins/main/pluginmaster.json
   ```

3. 输入 `/xlplugins`，搜索 SirenBox 并安装。

## 使用

- `/sirenbox` 或 `/sbox`：打开主窗口。
- `/sbox help`：查看全部命令。
- `/sbox leap`：打开跳跳乐面板，更多子命令见文档。

## 构建

需要 .NET 10 SDK 和本机已安装的 Dalamud（国服，API 15）。

```
dotnet build SirenBox/SirenBox.csproj -c Release
```

打包结果在 `SirenBox/bin/Release/SirenBox/latest.zip`。

## 许可证

AGPL-3.0-or-later
