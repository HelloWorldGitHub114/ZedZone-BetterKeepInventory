# Better Keep Inventory / 更好的死亡不掉落

《隔离区（ZED ZONE）》BepInEx 6 (IL2CPP) 开源代码模组（MIT 开源）：在支持死后复活的模式中实现**真正的完整死亡不掉落**。

- **Steam 创意工坊**：https://steamcommunity.com/sharedfiles/filedetails/?id=3847194939
- **同系列合集**：https://steamcommunity.com/sharedfiles/filedetails/?id=3846591879
- **前置依赖**：ZED ZONE Code Mod Loader（Steam Workshop ID: `3834614258`）
- **开源仓库（MIT）**：https://github.com/HelloWorldGitHub114/ZedZone-BetterKeepInventory

## 前置与安装

- **前置加载器**：需订阅并安装 BepInEx IL2CPP 代码模组加载器（Steam 创意工坊的 `ZED ZONE code mod loader` / `3834614258`，需运行其安装脚本启用 BepInEx），通过创意工坊订阅本模组或将打包产物放入游戏 `Mods\BetterKeepInventory\` 目录后**重启游戏**即可生效。
- **适用版本**：基于 2026-11-27 版《隔离区》开发并验证。

## 核心功能

- **全套装备与口袋完整保留**：覆盖**联机合作**、**单人灾变**与**尸潮模式**，复活后保留衣服与裤子、衣服口袋内的全部嵌套物品、头盔/面罩/披风/头饰、外骨骼及推进器/护盾模块、特殊装备、照明与手持设备、投掷物、第 4 武器槽及头盔隐藏设置。
  - 普通单人沙盒/剧情模式死亡为读档界面，不受本模组影响。
  - 离线尸潮模式下角色死亡仍会按原版规则结束本轮，并由原版尸潮基线写回入场存档快照。
- **复活状态完整收尾**：死亡时自动关闭手电/夜视仪等用电设备、复位外骨骼动作与飞行中的钩爪、写回特殊装备冷却、结束装弹与交互动作；复活后安全恢复持枪状态（兼容空手与空武器槽）并重置动态披风防瞬移拉丝。
- **硬核永久死亡尊重原版**：非尸潮模式下的硬核角色死亡始终走原版掉落，便于将遗产留给存活队友。
- **联机公平机制（全员安装才生效）**：
  - 采用基于原版可靠有序频道（`LiteNetLib ReliableOrdered`）的 9 字节事件驱动握手协议。
  - 在玩家入房、离房时自动核对当前已入座成员：全员（房主与所有客机）均安装本模组时自动生效；若房内有任意玩家未安装，全房（含房主）自动暂停并恢复原版死亡掉落，不踢人、不报错、不破坏联机同步。
  - 当未安装本模组的玩家离开房间后，其余已安装成员自动恢复死亡不掉落（建议联机队友在大厅集齐后再开局，避免局中进退房瞬间切换规则）。

## 配置说明

配置文件位于 `BepInEx\config\zedzone.betterkeepinventory.cfg`（支持搭配 [Zedtool - Mod Settings](https://steamcommunity.com/sharedfiles/filedetails/?id=3838476805) 在游戏内按 `F7` 实时调整）：

- `LeaveEmptyCorpse`（默认 `false`）：死亡时是否在原地留下空壳尸体。
  - `false`：死亡后不生成尸体。
  - `true`：在死亡位置留下保留原版外观的空壳尸体（内部无任何掉落物品，搜刮与解剖均不会多出装备；其普通保存与消失由原版处理）。
  - 单人模式按本地配置生效，联机模式由房主配置统一决定并同步全房；无论开关，大地图上的上次死亡地点标记都会按原版机制正常显示。

## 构建与安装

```powershell
# 自动探测 Steam 中的 ZED ZONE 目录并构建打包到 content/BetterKeepInventory
pwsh -NoProfile -File .\build.ps1

# 构建并安装到游戏 Mods 目录（需先关闭游戏）
pwsh -NoProfile -File .\build.ps1 -Install

# 手动指定游戏安装路径
pwsh -NoProfile -File .\build.ps1 -GameDir "<你的 ZED ZONE 安装路径>"
```

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。

---

# Better Keep Inventory (English)

A lightweight, plug-and-play BepInEx 6 (IL2CPP) code mod for **ZED ZONE** (MIT licensed) that provides true full-gear keep-inventory across respawnable game modes (**Multiplayer Co-op**, **Singleplayer Cataclysm**, and **Horde**).

- **Complete Loadout & Pocket Preservation**: Preserves clothing and all nested items inside clothing pockets, helmets/masks/cloaks/headwear, exoskeletons and thruster/shield modules, special gear, lighting/handheld devices, throwables, the 4th weapon slot, and helmet-visibility state on respawn.
- **Clean Respawn State Handling**: Safely shuts off powered lights/NVGs, resets exoskeleton states and active grapples, persists special-gear cooldowns, clears reload/interaction states, and restores weapon stance and dynamic cloak cleanly.
- **Hardcore Permadeath Respected**: Non-horde hardcore deaths always drop loot according to vanilla rules so teammates can recover legacy gear.
- **Fair Multiplayer Handshake (All-Players-Installed)**: Uses a 9-byte event-driven handshake over vanilla `LiteNetLib ReliableOrdered`. Automatically enabled only when the host and every seated client have the mod installed; if any player lacks it, the entire room falls back cleanly to vanilla death drops with zero kicks or errors.
- **Optional Empty Corpse**: Controlled via `LeaveEmptyCorpse` (default `false`) in `BepInEx/config/zedzone.betterkeepinventory.cfg` and synced from the Host in multiplayer. Vanilla map death markers remain active regardless of this setting.
- **Steam Workshop**: https://steamcommunity.com/sharedfiles/filedetails/?id=3847194939
- **Collection**: https://steamcommunity.com/sharedfiles/filedetails/?id=3846591879
- **Source Code (MIT)**: https://github.com/HelloWorldGitHub114/ZedZone-BetterKeepInventory
