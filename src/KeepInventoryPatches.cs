using System;
using HarmonyLib;
using LiteNetLib;
using ZedZone.Net;

namespace ZedZone.BetterKeepInventory
{
    /// <summary>
    /// 死亡保留与复活状态恢复辅助：保留完整 CharacterEquipmentData，并清理死亡瞬间的活动交互、武器、用电、外骨骼与钩爪状态。
    /// </summary>
    internal static class DeathCleanupHelper
    {
        internal static void CleanupLocalStateOnDeath(HumanCharacterController hcc)
        {
            if (hcc == null) return;

            // 1. 照明与手持电器关闭，防止死后或复活时出现照明开关失步与后台耗电
            var cd = hcc.characterData;
            var equip = cd != null ? cd.characterEquipmentData : null;
            if (equip != null)
            {
                if (equip.lightingToolItemData != null)
                    TryRun("lighting_off", () => PortableApplianceTicker.SetSwitch(equip.lightingToolItemData, false));

                var handhelds = equip.handheldDeviceItemDataAry;
                if (handhelds != null)
                {
                    for (int i = 0; i < handhelds.Length; i++)
                    {
                        var device = handhelds[i];
                        if (device != null)
                            TryRun("handheld_off", () => PortableApplianceTicker.SetSwitch(device, false));
                    }
                }
            }
            TryRun("clear_lighting", () =>
            {
                hcc.flashLightOnBeforeDriving = false;
                hcc.ClearLightingToolState();
            });

            // 2. 外骨骼、钩爪与特殊装备活动状态复位与冷却写回
            TryRun("exo_idle", () =>
            {
                var exo = hcc.exoskeleton;
                if (exo != null)
                {
                    exo.CancelAction();
                    exo.ForceIdle();
                }
            });
            TryRun("grapple_recover", () =>
            {
                var hook = hcc.grappleHook;
                if (hook != null && (hook.isReleasing || hook.isRecovering || hook.isUsing))
                {
                    hook.isReleasing = false;
                    hook.isRecovering = false;
                    if (hook.gameObject != null && hook.gameObject.activeSelf)
                        hook.gameObject.SetActive(false);
                    hcc.OnGrappleHookRecovered();
                }
            });
            TryRun("special_equip_store", () =>
            {
                var grenadeCannon = hcc.GetComponent<GrenadeCannonEquipment>();
                if (grenadeCannon != null)
                {
                    grenadeCannon.fireUntil = 0f;
                    grenadeCannon.restoreWeapon = false;
                    grenadeCannon.Store();
                }

                var resonanceCore = hcc.GetComponent<ResonanceCoreEquipment>();
                if (resonanceCore != null)
                    resonanceCore.Store();
            });

            // 3. 跳过倒地直接暴毙时的交互、搬运、骑行、建造与子弹时间收尾清理（仅在建造中结束建造，避免无条件触发拔枪）
            TryRun("unequip_holding", () => hcc.UnEquipHoldingItem());
            TryRun("release_lifting", () => hcc.ReleaseLiftingTerrainObject());
            TryRun("bicycle_dismount", () => BicycleRiderRig.DismountForControl(hcc, "death"));
            TryRun("finish_build", () =>
            {
                if (hcc.isBuildingObject)
                    hcc.OnFinishBuildObject();
            });
            TryRun("cancel_action", () =>
            {
                var actionMgr = CharacterActionManager.instance;
                if (actionMgr != null)
                    actionMgr.CancelPlayerAction();
            });
            TryRun("end_bullettime", () => hcc.EndBulletTime());
            TryRun("normalize_ctrl", () => hcc.NormalizeControlState());

            // 4. 最终收枪、结束装弹并解绑近战碰撞体（置于清理末尾，防止前置流程再次拔枪；不卸载装备数据）
            TryRun("reload_finish", () => hcc.OnReloadMagazineFinish());
            TryRun("unbind_melee", () => hcc.UnbindMeleeWeapon());
            TryRun("holster_weapon", () => hcc.HolsterWeapon(true, false));
        }

        internal static void RestoreLocalStateOnRespawn(HumanCharacterController hcc)
        {
            if (hcc == null) return;

            // 1. 仅在当前武器槽存在真实有效武器时才尝试补装与拔枪，防止空槽/占位物/负索引触发原生空引用或越界
            TryRun("respawn_weapon", () =>
            {
                var cd = hcc.characterData;
                var equip = cd != null ? cd.characterEquipmentData : null;
                var weapons = equip != null ? equip.weaponItemDataAry : null;
                int idx = equip != null ? equip.currentWeaponIndex : -1;
                bool hasValidWeapon = weapons != null
                    && idx >= 0
                    && idx < weapons.Length
                    && weapons[idx] != null
                    && weapons[idx].itemId >= 0;

                if (!hasValidWeapon)
                    return;

                if (hcc.rangedWeapon == null && hcc.meleeWeapon == null)
                    hcc.EquipWeapon_WeaponSlot(idx);

                if (hcc.holsterWeapon)
                    hcc.PullOutWeapon();
            });

            // 2. 无论空手还是持枪，独立刷新武器槽背挂显示
            TryRun("respawn_weapon_display", () => hcc.RefreshWeaponSlotDisplay());

            // 3. 通知动态披风已瞬移，避免从死亡点拉丝到复活点
            TryRun("respawn_cloak", () =>
            {
                var cloak = hcc.ProceduralCloakInstance;
                if (cloak == null)
                    cloak = hcc.proceduralCloak;
                if (cloak != null)
                    cloak.NotifyTeleport();
            });
        }

        private static void TryRun(string tag, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("cleanup_" + tag, ex);
            }
        }
    }

    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.NetBuildCorpseInventory))]
    internal static class Patch_HumanCharacterController_NetBuildCorpseInventory
    {
        [HarmonyPrefix]
        private static bool Prefix(HumanCharacterController __instance, ref InventoryData __result)
        {
            try
            {
                if (__instance == null) return true;
                var cd = __instance.characterData;
                if (!KeepInventoryProtocol.IsKeepInventoryActiveLocally(cd))
                {
                    KeepInventoryProtocol.LocalKeptInventoryOnLastDeath = false;
                    return true;
                }

                DeathCleanupHelper.CleanupLocalStateOnDeath(__instance);
                KeepInventoryProtocol.LocalKeptInventoryOnLastDeath = true;

                bool leaveEmptyCorpse = KeepInventoryProtocol.GetEffectiveLeaveEmptyCorpse();
                __result = leaveEmptyCorpse ? KeepInventoryProtocol.CreateEmptyCorpseInventory() : null;
                return false;
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("net_build_corpse", ex);
                KeepInventoryProtocol.LocalKeptInventoryOnLastDeath = false;
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.NetApplyLocalRespawn))]
    internal static class Patch_HumanCharacterController_NetApplyLocalRespawn
    {
        [HarmonyPostfix]
        private static void Postfix(HumanCharacterController __instance)
        {
            try
            {
                if (!KeepInventoryProtocol.LocalKeptInventoryOnLastDeath) return;
                KeepInventoryProtocol.LocalKeptInventoryOnLastDeath = false;
                DeathCleanupHelper.RestoreLocalStateOnRespawn(__instance);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("net_respawn", ex);
            }
        }
    }

    [HarmonyPatch(typeof(NetPlayerDeath), nameof(NetPlayerDeath.HostOnClientLeaving))]
    internal static class Patch_NetPlayerDeath_HostOnClientLeaving
    {
        [HarmonyPrefix]
        private static void Prefix(int playerId, out int __state)
        {
            __state = KeepInventoryProtocol.BeginHostClientLeaving(playerId);
        }

        [HarmonyFinalizer]
        private static void Finalizer(int __state)
        {
            KeepInventoryProtocol.EndHostClientLeaving(__state);
        }
    }

    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.BuildCorpseInventoryFromData))]
    internal static class Patch_HumanCharacterController_BuildCorpseInventoryFromData
    {
        [HarmonyPrefix]
        private static bool Prefix(CharacterData cd, ref InventoryData __result)
        {
            try
            {
                if (!KeepInventoryProtocol.ShouldSuppressHostLeavingCorpse(cd))
                    return true;

                bool leaveEmptyCorpse = KeepInventoryProtocol.GetEffectiveLeaveEmptyCorpse();
                __result = leaveEmptyCorpse ? KeepInventoryProtocol.CreateEmptyCorpseInventory() : null;
                return false;
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("host_build_corpse", ex);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(NetCodec), nameof(NetCodec.Dispatch))]
    internal static class Patch_NetCodec_Dispatch
    {
        [HarmonyPrefix]
        private static bool Prefix(NetPeer peer, NetPacketReader reader)
        {
            try
            {
                if (KeepInventoryProtocol.TryConsumePacket(peer, reader))
                    return false;
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("netcodec_dispatch", ex);
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(NetworkManager), nameof(NetworkManager.StartHost))]
    internal static class Patch_NetworkManager_StartHost
    {
        [HarmonyPrefix]
        private static void Prefix(NetworkManager __instance, out bool __state)
        {
            __state = __instance != null && NetworkManager.isHost;
        }

        [HarmonyPostfix]
        private static void Postfix(NetworkManager __instance, bool __result, bool __state)
        {
            try
            {
                if (!__state && __result && NetworkManager.isHost)
                    KeepInventoryProtocol.OnHostSessionStarted(__instance);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("start_host", ex);
            }
        }
    }

    [HarmonyPatch(typeof(NetworkManager), nameof(NetworkManager.SeatPeer))]
    internal static class Patch_NetworkManager_SeatPeer
    {
        [HarmonyPostfix]
        private static void Postfix(NetworkManager __instance, NetPeer peer)
        {
            try
            {
                KeepInventoryProtocol.OnHostSeatPeerPostfix(__instance, peer);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("seat_peer", ex);
            }
        }
    }

    [HarmonyPatch(typeof(NetworkManager), nameof(NetworkManager.OnHostPeerDisconnected))]
    internal static class Patch_NetworkManager_OnHostPeerDisconnected
    {
        [HarmonyPostfix]
        private static void Postfix(NetworkManager __instance, NetPeer peer)
        {
            try
            {
                KeepInventoryProtocol.OnHostPeerDisconnectedPostfix(__instance, peer);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("host_peer_disc", ex);
            }
        }
    }

    [HarmonyPatch(typeof(NetworkManager), nameof(NetworkManager.OnClientReceiveWelcome))]
    internal static class Patch_NetworkManager_OnClientReceiveWelcome
    {
        [HarmonyPostfix]
        private static void Postfix(NetworkManager __instance, NetPeer peer)
        {
            try
            {
                KeepInventoryProtocol.OnClientReceiveWelcomePostfix(__instance, peer);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("client_welcome", ex);
            }
        }
    }

    [HarmonyPatch(typeof(NetworkManager), nameof(NetworkManager.OnClientDisconnected))]
    internal static class Patch_NetworkManager_OnClientDisconnected
    {
        [HarmonyPostfix]
        private static void Postfix(NetworkManager __instance, NetPeer peer)
        {
            try
            {
                if (__instance != null && __instance.m_hostPeer != null && peer != null && __instance.m_hostPeer.Pointer != peer.Pointer)
                    return;
                KeepInventoryProtocol.OnClientDisconnectedOrRelayFallback();
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("client_disc", ex);
            }
        }
    }

    [HarmonyPatch(typeof(NetworkManager), nameof(NetworkManager.ShutdownInternal))]
    internal static class Patch_NetworkManager_ShutdownInternal
    {
        [HarmonyPostfix]
        private static void Postfix()
        {
            try
            {
                KeepInventoryProtocol.ResetAllSessionState("ShutdownInternal");
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("shutdown_internal", ex);
            }
        }
    }

    [HarmonyPatch(typeof(NetworkManager), nameof(NetworkManager.Update))]
    internal static class Patch_NetworkManager_Update
    {
        [HarmonyPostfix]
        private static void Postfix(NetworkManager __instance)
        {
            try
            {
                KeepInventoryProtocol.OnNetworkManagerUpdatePostfix(__instance);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("nm_update", ex);
            }
        }
    }
}
