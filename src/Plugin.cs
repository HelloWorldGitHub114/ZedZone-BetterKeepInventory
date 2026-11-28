using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace ZedZone.BetterKeepInventory
{
    /// <summary>
    /// 更好的死亡不掉落（Better Keep Inventory）插件入口：
    /// 在可复活模式（联机合作、单人灾变、离线/联机尸潮）下保留死亡时的全套装备与衣物口袋物品；
    /// 联机时仅在当前房间全员均安装本模组时自动生效，任意玩家未安装则全房自动回退原版掉落。
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public class Plugin : BasePlugin
    {
        public const string PluginGuid = "zedzone.betterkeepinventory";
        public const string PluginName = "Better Keep Inventory";
        public const string PluginVersion = "1.0.0";

        internal static ManualLogSource Logs;
        internal static ConfigEntry<bool> LeaveEmptyCorpse;
        internal static int MainThreadId;

        private static readonly HashSet<string> s_loggedErrorTags = new HashSet<string>(StringComparer.Ordinal);
        private static string s_pendingToastZh;
        private static string s_pendingToastEn;

        public override void Load()
        {
            Logs = Log;
            MainThreadId = Thread.CurrentThread.ManagedThreadId;

            LeaveEmptyCorpse = Config.Bind(
                "General",
                "LeaveEmptyCorpse",
                false,
                "死亡时是否在原地留下空壳尸体（默认 false 不留尸体；设为 true 保留原版外观的空尸体，内部无任何掉落物品，搜刮与解剖均不会多出装备。无论开关，大地图死亡标记均照常保留；单人生效于本地，联机由房主配置统一同步全房）。");
            LeaveEmptyCorpse.SettingChanged += (_, _) => KeepInventoryProtocol.NotifyHostCorpseSettingChanged();

            var harmony = new Harmony(PluginGuid);
            int applied = 0;
            int skipped = 0;

            Type[] patchTypes =
            {
                typeof(Patch_HumanCharacterController_NetBuildCorpseInventory),
                typeof(Patch_HumanCharacterController_NetApplyLocalRespawn),
                typeof(Patch_NetPlayerDeath_HostOnClientLeaving),
                typeof(Patch_HumanCharacterController_BuildCorpseInventoryFromData),
                typeof(Patch_NetCodec_Dispatch),
                typeof(Patch_NetworkManager_StartHost),
                typeof(Patch_NetworkManager_SeatPeer),
                typeof(Patch_NetworkManager_OnHostPeerDisconnected),
                typeof(Patch_NetworkManager_OnClientReceiveWelcome),
                typeof(Patch_NetworkManager_OnClientDisconnected),
                typeof(Patch_NetworkManager_ShutdownInternal),
                typeof(Patch_NetworkManager_Update),
            };

            foreach (Type patchType in patchTypes)
            {
                if (PatchOne(harmony, patchType))
                    applied++;
                else
                    skipped++;
            }

            // 全部补丁均成功挂钩时才启用联机协议，避免未来游戏大改导致半套补丁继续握手
            KeepInventoryProtocol.MultiplayerHandshakeHealthy = (skipped == 0);
            if (skipped > 0)
                Log.LogWarning($"{PluginName}: {skipped} patch group(s) failed; multiplayer mode disabled for safety.");

            int hooked = harmony.GetPatchedMethods().Count();
            Log.LogInfo($"{PluginName} {PluginVersion}: {applied} patch group(s) applied, {skipped} skipped, {hooked} method(s) hooked.");
        }

        private static bool PatchOne(Harmony harmony, Type patchType)
        {
            try
            {
                harmony.PatchAll(patchType);
                return true;
            }
            catch (Exception ex)
            {
                Logs?.LogWarning($"Patch {patchType.Name} skipped: {ex.Message}");
                return false;
            }
        }

        internal static bool IsChinese()
        {
            try
            {
                var gc = GameController.instance;
                var settings = gc != null ? gc.gameSettings : null;
                if (settings != null)
                    return settings.gameLanguage == GameLanguage.SimplifiedChinese;
            }
            catch
            {
                // 游戏配置尚未加载完成时回退到系统语言
            }

            return CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        }

        internal static string L(string zh, string en) => IsChinese() ? zh : en;

        /// <summary>
        /// 仅在现有 SystemNotificationPanel._instance 已初始化时弹提示，避免大厅/加载阶段触发懒加载创建空白面板；
        /// 面板尚未就绪时保留最新一条待提示文本并记日志，进入游戏后自动补发。
        /// </summary>
        internal static void Notify(string zh, string en)
        {
            string text = L(zh, en);
            Logs?.LogInfo("[Notify] " + text);

            try
            {
                if (SystemNotificationPanel._instance != null)
                {
                    s_pendingToastZh = null;
                    s_pendingToastEn = null;
                    SystemNotificationPanel.ShowNotificationSafe(text, false);
                    return;
                }
            }
            catch (Exception ex)
            {
                LogOnce("notify", ex);
                return;
            }

            s_pendingToastZh = zh;
            s_pendingToastEn = en;
        }

        internal static void ClearPendingNotification()
        {
            s_pendingToastZh = null;
            s_pendingToastEn = null;
        }

        internal static void TryFlushPendingNotification()
        {
            if (s_pendingToastZh == null && s_pendingToastEn == null) return;
            try
            {
                if (SystemNotificationPanel._instance == null) return;
                string text = L(s_pendingToastZh, s_pendingToastEn);
                s_pendingToastZh = null;
                s_pendingToastEn = null;
                SystemNotificationPanel.ShowNotificationSafe(text, false);
            }
            catch (Exception ex)
            {
                s_pendingToastZh = null;
                s_pendingToastEn = null;
                LogOnce("notify_flush", ex);
            }
        }

        internal static void LogOnce(string tag, Exception ex)
        {
            if (!s_loggedErrorTags.Add(tag)) return;
            Logs?.LogWarning($"[{tag}] {ex.GetType().Name}: {ex.Message}");
        }
    }
}
