using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using LiteNetLib;
using LiteNetLib.Utils;
using UnityEngine;
using ZedZone.Net;

namespace ZedZone.BetterKeepInventory
{
    /// <summary>
    /// 联机全员安装握手协议与会话状态管理：
    /// 使用 9 字节定长 ReliableOrdered（频道 0）自定义控制帧，在房主与客户端之间完成能力声明（ClientHello）、
    /// 全房策略同步（HostPolicy）与版本签收（ClientAck），确保只有当前座位表全员安装本模组时才启用死亡不掉落。
    /// </summary>
    internal static class KeepInventoryProtocol
    {
        // 9 字节线格式：[ushort MsgId=97][uint Magic="BKI1"][byte Version=1][byte TypeAndFlags][byte Epoch]
        private const int WirePacketLength = 9;
        private const ushort MsgId = 97;
        private const uint ProtocolMagic = 0x31494B42u; // "BKI1"
        private const byte ProtocolVersion = 1;
        private const byte ChannelNumber = 0;

        private const byte TypeMask = 0xC0;
        private const byte TypeClientHello = 0x00;
        private const byte PayloadClientHello = 0x01;
        private const byte TypeClientAck = 0x40;
        private const byte TypeHostPolicy = 0x80;
        private const byte FlagRoomActive = 0x01;
        private const byte FlagLeaveEmptyCorpse = 0x02;

        private const float HandshakeGraceSeconds = 2.0f;
        private const float ClientPauseToastGraceSeconds = 1.5f;
        private const float ClientHelloRetrySeconds = 1.0f;
        private const float ClientNoHostModNoticeSeconds = 3.0f;

        private struct AckRecord
        {
            public IntPtr PeerPtr;
            public byte Epoch;
            public bool Active;
        }

        private struct QueuedPacket
        {
            public IntPtr PeerPtr;
            public byte TypeAndFlags;
            public byte Epoch;
        }

        // 仅在全部补丁完整挂钩时启用联机握手与联机保留
        internal static bool MultiplayerHandshakeHealthy = true;

        // 房主侧状态：全部以原生 IntPtr（peer.Pointer）与座位表 playerId 复核，避免 IL2CPP 包装对象判等失效
        private static readonly HashSet<IntPtr> s_moddedPeerPtrs = new HashSet<IntPtr>();
        private static readonly Dictionary<int, IntPtr> s_moddedPtrByPlayerId = new Dictionary<int, IntPtr>();
        private static readonly Dictionary<int, AckRecord> s_ackByPlayerId = new Dictionary<int, AckRecord>();
        private static readonly List<int> s_prunePlayerIds = new List<int>(8);
        private static readonly List<NetPeer> s_broadcastTargets = new List<NetPeer>(8);

        private static bool s_hostRoomActive = true;
        private static byte s_hostPolicyEpoch = 1;
        private static bool s_hostEverAnnouncedPause;
        private static float s_pendingPauseToastDeadline = -1f;
        private static volatile bool s_hostCorpseConfigDirty;

        // 客户端侧状态：默认关闭，直到收到当前房主下发的 HostPolicy(active=true)
        private static bool s_clientRoomActive;
        private static bool s_clientLeaveEmptyCorpse;
        private static bool s_clientHasReceivedPolicy;
        private static bool s_clientEverAnnouncedActive;
        private static bool s_clientEverAnnouncedPause;
        private static float s_clientPendingPauseToastDeadline = -1f;
        private static float s_clientHelloRetryDeadline = -1f;
        private static float s_clientNoHostModNoticeDeadline = -1f;
        private static bool s_clientHelloRetried;

        // 倒地掉线结算作用域：仅在 NetPlayerDeath.HostOnClientLeaving 执行期间记录正在离席的 playerId
        private static int s_hostLeavingPlayerId = -1;

        // 极少数非主线程收包兜底队列，由 NetworkManager.Update 在主线程消费
        private static readonly ConcurrentQueue<QueuedPacket> s_offThreadPackets = new ConcurrentQueue<QueuedPacket>();

        // 本地复活恢复标记：仅当本次死亡实际走了本模组的保留分支时，才在复活后补救持枪与披风状态
        internal static bool LocalKeptInventoryOnLastDeath;

        internal static void NotifyHostCorpseSettingChanged()
        {
            s_hostCorpseConfigDirty = true;
        }

        /// <summary>
        /// 获取当前生效的“是否留空壳裸尸”设定：单人或房主读取本地配置，联机客机统一跟随房主下发的策略。
        /// </summary>
        internal static bool GetEffectiveLeaveEmptyCorpse()
        {
            if (!NetworkManager.isOnline || NetworkManager.isHost)
                return Plugin.LeaveEmptyCorpse != null && Plugin.LeaveEmptyCorpse.Value;

            if (NetworkManager.isClient)
                return s_clientLeaveEmptyCorpse;

            return false;
        }

        internal static bool IsHardcorePermadeath(CharacterData cd)
        {
            if (cd == null) return false;
            return cd.isHardcore && !GameConfigs.IsHordeMode;
        }

        /// <summary>
        /// 判定当前本地玩家死亡是否应启用全套装备保留。
        /// </summary>
        internal static bool IsKeepInventoryActiveLocally(CharacterData cd)
        {
            if (IsHardcorePermadeath(cd))
                return false;

            if (!NetworkManager.isOnline)
                return true;

            if (!MultiplayerHandshakeHealthy)
                return false;

            if (NetworkManager.isHost)
            {
                var nm = NetworkManager.instance;
                if (nm != null)
                    ReconcileHostState(nm, allowBroadcast: true);
                return s_hostRoomActive;
            }

            if (NetworkManager.isClient)
                return s_clientRoomActive;

            return false;
        }

        /// <summary>
        /// 构造与原版 BuildCorpseInventoryFromData 结构一致的空尸体容器（无任何物品）。
        /// </summary>
        internal static InventoryData CreateEmptyCorpseInventory()
        {
            var inv = new InventoryData();
            inv.inventoryId = Guid.NewGuid().ToString();
            inv.inventorySizeX = 16;
            inv.inventorySizeY = 24;
            return inv;
        }

        internal static void OnHostSessionStarted(NetworkManager nm)
        {
            ResetAllSessionState("StartHost");
            s_hostRoomActive = true;
            s_hostPolicyEpoch = 1;
            if (nm != null)
                ReconcileHostState(nm, allowBroadcast: false);
            Plugin.Logs?.LogInfo("[Protocol] Host session started; strict all-installed keep-inventory ready.");
        }

        internal static void ResetAllSessionState(string reason)
        {
            s_moddedPeerPtrs.Clear();
            s_moddedPtrByPlayerId.Clear();
            s_ackByPlayerId.Clear();
            s_hostRoomActive = true;
            s_hostPolicyEpoch = 1;
            s_hostEverAnnouncedPause = false;
            s_pendingPauseToastDeadline = -1f;
            s_hostCorpseConfigDirty = false;

            s_clientRoomActive = false;
            s_clientLeaveEmptyCorpse = false;
            s_clientHasReceivedPolicy = false;
            s_clientEverAnnouncedActive = false;
            s_clientEverAnnouncedPause = false;
            s_clientPendingPauseToastDeadline = -1f;
            s_clientHelloRetryDeadline = -1f;
            s_clientNoHostModNoticeDeadline = -1f;
            s_clientHelloRetried = false;
            s_hostLeavingPlayerId = -1;
            LocalKeptInventoryOnLastDeath = false;

            while (s_offThreadPackets.TryDequeue(out _)) { }
            Plugin.ClearPendingNotification();

            Plugin.Logs?.LogInfo($"[Protocol] Session state reset ({reason}).");
        }

        internal static void OnClientDisconnectedOrRelayFallback()
        {
            bool wasActive = s_clientRoomActive || s_clientHasReceivedPolicy;
            s_clientRoomActive = false;
            s_clientLeaveEmptyCorpse = false;
            s_clientHasReceivedPolicy = false;
            s_clientEverAnnouncedActive = false;
            s_clientEverAnnouncedPause = false;
            s_clientPendingPauseToastDeadline = -1f;
            s_clientHelloRetryDeadline = -1f;
            s_clientNoHostModNoticeDeadline = -1f;
            s_clientHelloRetried = false;
            LocalKeptInventoryOnLastDeath = false;
            while (s_offThreadPackets.TryDequeue(out _)) { }
            Plugin.ClearPendingNotification();

            if (wasActive)
                Plugin.Logs?.LogInfo("[Protocol] Client policy cleared on disconnect / relay transition.");
        }

        /// <summary>
        /// 客户端完成欢迎入房后向当前房主发送一次 ClientHello，并挂起 1 秒补发与 3 秒房主未装提示。
        /// </summary>
        internal static void OnClientReceiveWelcomePostfix(NetworkManager nm, NetPeer peer)
        {
            if (!MultiplayerHandshakeHealthy) return;
            if (nm == null || peer == null) return;
            if (!NetworkManager.isClient) return;
            if (nm.clientState != NetClientState.Joined) return;

            var hostPeer = nm.m_hostPeer;
            if (hostPeer == null || hostPeer.Pointer != peer.Pointer)
                return;

            s_clientRoomActive = false;
            s_clientLeaveEmptyCorpse = false;
            s_clientHasReceivedPolicy = false;
            s_clientEverAnnouncedActive = false;
            s_clientEverAnnouncedPause = false;
            s_clientPendingPauseToastDeadline = -1f;
            s_clientHelloRetried = false;

            float now = Time.realtimeSinceStartup;
            s_clientHelloRetryDeadline = now + ClientHelloRetrySeconds;
            s_clientNoHostModNoticeDeadline = now + ClientNoHostModNoticeSeconds;

            SendWirePacket(peer, PayloadClientHello, 0);
            Plugin.Logs?.LogInfo("[Protocol] Client joined room; sent ClientHello to host.");
        }

        /// <summary>
        /// 房主 SeatPeer 后置核对：仅在连接确实进入 m_peerByPlayerId 座位表后才纳入全房校验（过滤满房拒绝）。
        /// </summary>
        internal static void OnHostSeatPeerPostfix(NetworkManager nm, NetPeer peer)
        {
            if (!MultiplayerHandshakeHealthy) return;
            if (nm == null || peer == null || !NetworkManager.isHost) return;

            int seatedPlayerId = FindSeatedPlayerIdByPointer(nm, peer.Pointer);
            if (seatedPlayerId < 0)
                return;

            bool prevActive = s_hostRoomActive;
            bool newlyModded = s_moddedPeerPtrs.Contains(peer.Pointer);
            if (newlyModded)
            {
                s_moddedPtrByPlayerId[seatedPlayerId] = peer.Pointer;
            }
            else
            {
                s_moddedPtrByPlayerId.Remove(seatedPlayerId);
                s_ackByPlayerId.Remove(seatedPlayerId);
            }

            bool allModded = ComputeAllSeatedModded(nm);
            if (allModded != prevActive)
            {
                s_hostRoomActive = allModded;
                AdvanceHostEpoch();
                BroadcastHostPolicyToModdedPeers(nm);
            }
            else if (newlyModded)
            {
                SendHostPolicy(peer);
            }

            if (!allModded)
            {
                // 立即暂停生效，但延迟 2 秒再弹提示，避免正常握手 RTT 期间误报
                if (s_pendingPauseToastDeadline < 0f && !s_hostEverAnnouncedPause)
                    s_pendingPauseToastDeadline = Time.realtimeSinceStartup + HandshakeGraceSeconds;
            }
            else
            {
                s_pendingPauseToastDeadline = -1f;
            }
        }

        internal static int BeginHostClientLeaving(int playerId)
        {
            int prev = s_hostLeavingPlayerId;
            s_hostLeavingPlayerId = playerId;
            return prev;
        }

        internal static void EndHostClientLeaving(int prevPlayerId)
        {
            s_hostLeavingPlayerId = prevPlayerId;
        }

        /// <summary>
        /// 房主处理倒地掉线（HostOnClientLeaving -> BuildCorpseInventoryFromData）：
        /// 仅在当前全房开启且该掉线玩家已签收当前 epoch 的开启策略时才免除掉落，防止 50ms 切换窗口丢装备。
        /// </summary>
        internal static bool ShouldSuppressHostLeavingCorpse(CharacterData cd)
        {
            if (!MultiplayerHandshakeHealthy) return false;
            if (s_hostLeavingPlayerId < 0) return false;
            if (!NetworkManager.isHost) return false;
            if (IsHardcorePermadeath(cd)) return false;
            if (!s_hostRoomActive) return false;

            if (!s_ackByPlayerId.TryGetValue(s_hostLeavingPlayerId, out AckRecord ack))
                return false;

            if (!ack.Active || ack.Epoch != s_hostPolicyEpoch)
                return false;

            if (!s_moddedPtrByPlayerId.TryGetValue(s_hostLeavingPlayerId, out IntPtr moddedPtr) || moddedPtr != ack.PeerPtr)
                return false;

            return true;
        }

        /// <summary>
        /// 房主在 OnHostPeerDisconnected Postfix（位于 HostOnClientLeaving 之后）清理离席成员并重算全房资格。
        /// </summary>
        internal static void OnHostPeerDisconnectedPostfix(NetworkManager nm, NetPeer peer)
        {
            if (nm == null || !NetworkManager.isHost) return;

            if (peer != null)
            {
                IntPtr ptr = peer.Pointer;
                s_moddedPeerPtrs.Remove(ptr);
                PrunePeerPointerFromHostMaps(ptr);
            }

            bool prevActive = s_hostRoomActive;
            ReconcileHostState(nm, allowBroadcast: true);

            if (!prevActive && s_hostRoomActive)
            {
                s_pendingPauseToastDeadline = -1f;
                if (s_hostEverAnnouncedPause)
                {
                    s_hostEverAnnouncedPause = false;
                    Plugin.Notify(
                        "房间当前所有玩家均已安装 Better Keep Inventory，死亡不掉落已自动恢复。",
                        "All seated players have Better Keep Inventory. Full keep-inventory resumed.");
                }
            }
            else if (s_hostRoomActive)
            {
                s_pendingPauseToastDeadline = -1f;
                s_hostEverAnnouncedPause = false;
            }
        }

        /// <summary>
        /// 主线程每帧回调：消费兜底队列、检查 2 秒握手提示宽限、并在进入游戏后补发大厅期暂存通知。
        /// </summary>
        internal static void OnNetworkManagerUpdatePostfix(NetworkManager nm)
        {
            if (nm != null && MultiplayerHandshakeHealthy)
            {
                while (s_offThreadPackets.TryDequeue(out QueuedPacket qp))
                    ProcessParsedPacketOnMainThread(nm, qp.PeerPtr, null, qp.TypeAndFlags, qp.Epoch);

                if (s_hostCorpseConfigDirty)
                {
                    s_hostCorpseConfigDirty = false;
                    if (NetworkManager.isHost)
                    {
                        // 仅同步尸体外观选项，保持 s_hostPolicyEpoch 不变，避免使已签收的保装确认失效
                        BroadcastHostPolicyToModdedPeers(nm);
                        Plugin.Logs?.LogInfo($"[Protocol] Host updated LeaveEmptyCorpse={GetEffectiveLeaveEmptyCorpse()}, broadcast with epoch={s_hostPolicyEpoch}.");
                    }
                }

                float now = Time.realtimeSinceStartup;

                if (NetworkManager.isHost && s_pendingPauseToastDeadline > 0f)
                {
                    if (s_hostRoomActive)
                    {
                        s_pendingPauseToastDeadline = -1f;
                    }
                    else if (now >= s_pendingPauseToastDeadline)
                    {
                        s_pendingPauseToastDeadline = -1f;
                        s_hostEverAnnouncedPause = true;
                        Plugin.Notify(
                            "检测到房间内有玩家未完成 Better Keep Inventory 握手，全房已自动暂停并恢复原版死亡掉落。",
                            "A seated player did not complete the Better Keep Inventory handshake. Paused room-wide (vanilla drops).");
                    }
                }

                if (NetworkManager.isClient)
                {
                    // 1 秒后未收到房主回包时补发一次 Hello（兜底偶发发送异常）
                    if (!s_clientHasReceivedPolicy && !s_clientHelloRetried && s_clientHelloRetryDeadline > 0f && now >= s_clientHelloRetryDeadline)
                    {
                        s_clientHelloRetried = true;
                        s_clientHelloRetryDeadline = -1f;
                        var hostPeer = nm.m_hostPeer;
                        if (nm.clientState == NetClientState.Joined && hostPeer != null)
                        {
                            SendWirePacket(hostPeer, PayloadClientHello, 0);
                            Plugin.Logs?.LogInfo("[Protocol] Client retried ClientHello to host.");
                        }
                    }

                    // 3 秒后仍无房主策略回包，友好提示当前房主未安装本模组
                    if (!s_clientHasReceivedPolicy && s_clientNoHostModNoticeDeadline > 0f && now >= s_clientNoHostModNoticeDeadline)
                    {
                        s_clientNoHostModNoticeDeadline = -1f;
                        if (nm.clientState == NetClientState.Joined && nm.m_hostPeer != null)
                        {
                            Plugin.Notify(
                                "当前房主未检测到 Better Keep Inventory，联机期间将按原版死亡规则运行。",
                                "Host does not have Better Keep Inventory. Running vanilla death drops in this room.");
                        }
                    }

                    // 客机侧暂停提示宽限：避免已装模组的新队友入房握手瞬间（约 20ms）触发“暂停->恢复”刷屏
                    if (s_clientPendingPauseToastDeadline > 0f)
                    {
                        if (s_clientRoomActive)
                        {
                            s_clientPendingPauseToastDeadline = -1f;
                        }
                        else if (now >= s_clientPendingPauseToastDeadline)
                        {
                            s_clientPendingPauseToastDeadline = -1f;
                            s_clientEverAnnouncedPause = true;
                            Plugin.Notify(
                                "当前房间存在未完成 Better Keep Inventory 握手的玩家，死亡不掉落已自动暂停。",
                                "Better Keep Inventory paused: another player in the room has not verified this mod.");
                        }
                    }
                }
            }

            Plugin.TryFlushPendingNotification();
        }

        /// <summary>
        /// NetCodec.Dispatch Prefix：仅拦截合法的 9 字节本模组控制帧；
        /// 非本模组帧严格恢复 reader 原有 Position（不归零、不 Recycle）并原样交还游戏。
        /// </summary>
        internal static bool TryConsumePacket(NetPeer peer, NetPacketReader reader)
        {
            if (!MultiplayerHandshakeHealthy) return false;
            if (peer == null || reader == null) return false;
            if (reader.AvailableBytes != WirePacketLength) return false;

            int savedPos = reader.Position;
            ushort id = reader.GetUShort();
            uint magic = reader.GetUInt();
            if (id != MsgId || magic != ProtocolMagic)
            {
                reader.SetPosition(savedPos);
                return false;
            }

            byte ver = reader.GetByte();
            byte tf = reader.GetByte();
            byte epoch = reader.GetByte();
            if (ver != ProtocolVersion || !IsValidWirePayload(tf, epoch))
            {
                reader.SetPosition(savedPos);
                return false;
            }

            if (Thread.CurrentThread.ManagedThreadId != Plugin.MainThreadId)
            {
                s_offThreadPackets.Enqueue(new QueuedPacket
                {
                    PeerPtr = peer.Pointer,
                    TypeAndFlags = tf,
                    Epoch = epoch
                });
                return true;
            }

            ProcessParsedPacketOnMainThread(NetworkManager.instance, peer.Pointer, peer, tf, epoch);
            return true;
        }

        private static bool IsValidWirePayload(byte tf, byte epoch)
        {
            if (tf == PayloadClientHello)
                return epoch == 0;

            byte type = (byte)(tf & TypeMask);
            byte extraBits = (byte)(tf & ~(TypeMask | FlagRoomActive | FlagLeaveEmptyCorpse));
            if (extraBits != 0)
                return false;

            if (type == TypeHostPolicy || type == TypeClientAck)
                return epoch != 0;

            return false;
        }

        private static void ProcessParsedPacketOnMainThread(
            NetworkManager nm,
            IntPtr peerPtr,
            NetPeer directPeer,
            byte tf,
            byte epoch)
        {
            if (nm == null || peerPtr == IntPtr.Zero) return;

            if (tf == PayloadClientHello)
            {
                if (!NetworkManager.isHost) return;
                HandleHostReceiveHello(nm, peerPtr, directPeer);
                return;
            }

            byte type = (byte)(tf & TypeMask);
            bool activeFlag = (tf & FlagRoomActive) != 0;
            bool leaveEmptyCorpseFlag = (tf & FlagLeaveEmptyCorpse) != 0;

            if (type == TypeClientAck)
            {
                if (!NetworkManager.isHost) return;
                HandleHostReceiveAck(nm, peerPtr, activeFlag, epoch);
                return;
            }

            if (type == TypeHostPolicy)
            {
                if (!NetworkManager.isClient) return;
                HandleClientReceivePolicy(nm, peerPtr, directPeer, activeFlag, leaveEmptyCorpseFlag, epoch);
            }
        }

        private static void HandleHostReceiveHello(NetworkManager nm, IntPtr peerPtr, NetPeer directPeer)
        {
            s_moddedPeerPtrs.Add(peerPtr);

            int playerId = FindSeatedPlayerIdByPointer(nm, peerPtr);
            NetPeer peer = directPeer;
            if (playerId >= 0)
            {
                s_moddedPtrByPlayerId[playerId] = peerPtr;
                if (peer == null)
                    peer = GetSeatedPeer(nm, playerId);
            }

            bool prevActive = s_hostRoomActive;
            bool allModded = ComputeAllSeatedModded(nm);
            if (allModded != prevActive)
            {
                s_hostRoomActive = allModded;
                AdvanceHostEpoch();
                BroadcastHostPolicyToModdedPeers(nm);

                if (allModded)
                {
                    s_pendingPauseToastDeadline = -1f;
                    if (s_hostEverAnnouncedPause)
                    {
                        s_hostEverAnnouncedPause = false;
                        Plugin.Notify(
                            "房间所有玩家均已完成 Better Keep Inventory 握手，死亡不掉落已恢复。",
                            "All seated players verified Better Keep Inventory. Full keep-inventory active.");
                    }
                }
            }
            else
            {
                // 即使房间总状态未变，也要向刚完成握手的客机回报当前策略并触发其签收
                if (peer != null)
                    SendHostPolicy(peer);
            }

            if (allModded)
                s_pendingPauseToastDeadline = -1f;

            Plugin.Logs?.LogInfo($"[Protocol] Host received ClientHello (playerId={playerId}, roomActive={s_hostRoomActive}, epoch={s_hostPolicyEpoch}).");
        }

        private static void HandleHostReceiveAck(NetworkManager nm, IntPtr peerPtr, bool ackedActive, byte epoch)
        {
            int playerId = FindSeatedPlayerIdByPointer(nm, peerPtr);
            if (playerId < 0) return;
            if (!s_moddedPtrByPlayerId.TryGetValue(playerId, out IntPtr expectedPtr) || expectedPtr != peerPtr)
                return;

            s_ackByPlayerId[playerId] = new AckRecord
            {
                PeerPtr = peerPtr,
                Epoch = epoch,
                Active = ackedActive
            };
        }

        private static void HandleClientReceivePolicy(
            NetworkManager nm,
            IntPtr peerPtr,
            NetPeer directPeer,
            bool roomActive,
            bool leaveEmptyCorpse,
            byte epoch)
        {
            var hostPeer = nm.m_hostPeer;
            if (hostPeer == null || hostPeer.Pointer != peerPtr)
                return;

            bool firstPolicy = !s_clientHasReceivedPolicy;
            bool prevActive = s_clientRoomActive;
            s_clientRoomActive = roomActive;
            s_clientLeaveEmptyCorpse = leaveEmptyCorpse;
            s_clientHasReceivedPolicy = true;
            s_clientHelloRetryDeadline = -1f;
            s_clientNoHostModNoticeDeadline = -1f;

            NetPeer replyPeer = directPeer ?? hostPeer;
            byte ackTf = (byte)(TypeClientAck
                | (roomActive ? FlagRoomActive : 0)
                | (leaveEmptyCorpse ? FlagLeaveEmptyCorpse : 0));
            SendWirePacket(replyPeer, ackTf, epoch);

            if (roomActive)
            {
                s_clientPendingPauseToastDeadline = -1f;
                if (!s_clientEverAnnouncedActive || s_clientEverAnnouncedPause)
                {
                    s_clientEverAnnouncedActive = true;
                    s_clientEverAnnouncedPause = false;
                    Plugin.Notify(
                        "全房已启用 Better Keep Inventory，死亡时将完整保留衣物与装备。",
                        "Better Keep Inventory is active for this room (all players verified).");
                }
            }
            else if (firstPolicy || prevActive)
            {
                // 立即停用生效，但延迟 1.5 秒再弹暂停提示，避免新装模组队友入房握手瞬间触发刷屏
                if (s_clientPendingPauseToastDeadline < 0f && !s_clientEverAnnouncedPause)
                    s_clientPendingPauseToastDeadline = Time.realtimeSinceStartup + ClientPauseToastGraceSeconds;
            }

            Plugin.Logs?.LogInfo($"[Protocol] Client applied HostPolicy(active={roomActive}, leaveEmptyCorpse={leaveEmptyCorpse}, epoch={epoch}) and sent ClientAck.");
        }

        private static void ReconcileHostState(NetworkManager nm, bool allowBroadcast)
        {
            var map = nm.m_peerByPlayerId;
            if (map == null) return;

            // 清理已经离座或原生连接地址发生变化的旧条目
            s_prunePlayerIds.Clear();
            foreach (var kv in s_moddedPtrByPlayerId)
            {
                if (!map.ContainsKey(kv.Key))
                {
                    s_prunePlayerIds.Add(kv.Key);
                }
                else
                {
                    var livePeer = map[kv.Key];
                    if (livePeer == null || livePeer.Pointer != kv.Value)
                        s_prunePlayerIds.Add(kv.Key);
                }
            }
            for (int i = 0; i < s_prunePlayerIds.Count; i++)
            {
                int pid = s_prunePlayerIds[i];
                s_moddedPtrByPlayerId.Remove(pid);
                s_ackByPlayerId.Remove(pid);
            }

            s_prunePlayerIds.Clear();
            foreach (var kv in s_ackByPlayerId)
            {
                if (!map.ContainsKey(kv.Key))
                {
                    s_prunePlayerIds.Add(kv.Key);
                }
                else
                {
                    var livePeer = map[kv.Key];
                    if (livePeer == null || livePeer.Pointer != kv.Value.PeerPtr)
                        s_prunePlayerIds.Add(kv.Key);
                }
            }
            for (int i = 0; i < s_prunePlayerIds.Count; i++)
                s_ackByPlayerId.Remove(s_prunePlayerIds[i]);

            bool allModded = ComputeAllSeatedModded(nm);
            if (allModded != s_hostRoomActive)
            {
                s_hostRoomActive = allModded;
                AdvanceHostEpoch();
                if (allowBroadcast)
                    BroadcastHostPolicyToModdedPeers(nm);
            }
        }

        private static bool ComputeAllSeatedModded(NetworkManager nm)
        {
            var map = nm.m_peerByPlayerId;
            if (map == null || map.Count == 0)
                return true;

            foreach (var entry in map)
            {
                int playerId = entry.Key;
                NetPeer livePeer = entry.Value;
                if (livePeer == null) continue;

                IntPtr ptr = livePeer.Pointer;
                if (s_moddedPtrByPlayerId.TryGetValue(playerId, out IntPtr recordedPtr) && recordedPtr == ptr)
                    continue;

                if (s_moddedPeerPtrs.Contains(ptr))
                {
                    s_moddedPtrByPlayerId[playerId] = ptr;
                    continue;
                }

                return false;
            }

            return true;
        }

        private static int FindSeatedPlayerIdByPointer(NetworkManager nm, IntPtr peerPtr)
        {
            var map = nm.m_peerByPlayerId;
            if (map == null || peerPtr == IntPtr.Zero) return -1;

            foreach (var entry in map)
            {
                var p = entry.Value;
                if (p != null && p.Pointer == peerPtr)
                    return entry.Key;
            }

            return -1;
        }

        private static NetPeer GetSeatedPeer(NetworkManager nm, int playerId)
        {
            var map = nm.m_peerByPlayerId;
            if (map == null || !map.ContainsKey(playerId)) return null;
            return map[playerId];
        }

        private static void PrunePeerPointerFromHostMaps(IntPtr peerPtr)
        {
            if (peerPtr == IntPtr.Zero) return;

            s_prunePlayerIds.Clear();
            foreach (var kv in s_moddedPtrByPlayerId)
            {
                if (kv.Value == peerPtr)
                    s_prunePlayerIds.Add(kv.Key);
            }
            for (int i = 0; i < s_prunePlayerIds.Count; i++)
            {
                int pid = s_prunePlayerIds[i];
                s_moddedPtrByPlayerId.Remove(pid);
                s_ackByPlayerId.Remove(pid);
            }

            s_prunePlayerIds.Clear();
            foreach (var kv in s_ackByPlayerId)
            {
                if (kv.Value.PeerPtr == peerPtr)
                    s_prunePlayerIds.Add(kv.Key);
            }
            for (int i = 0; i < s_prunePlayerIds.Count; i++)
                s_ackByPlayerId.Remove(s_prunePlayerIds[i]);
        }

        private static void AdvanceHostEpoch()
        {
            s_hostPolicyEpoch++;
            if (s_hostPolicyEpoch == 0)
                s_hostPolicyEpoch = 1;
        }

        private static void BroadcastHostPolicyToModdedPeers(NetworkManager nm)
        {
            var map = nm.m_peerByPlayerId;
            if (map == null || map.Count == 0) return;

            s_broadcastTargets.Clear();
            foreach (var entry in map)
            {
                var peer = entry.Value;
                if (peer == null) continue;
                if (s_moddedPtrByPlayerId.TryGetValue(entry.Key, out IntPtr ptr) && ptr == peer.Pointer)
                    s_broadcastTargets.Add(peer);
            }

            for (int i = 0; i < s_broadcastTargets.Count; i++)
                SendHostPolicy(s_broadcastTargets[i]);
            s_broadcastTargets.Clear();
        }

        private static void SendHostPolicy(NetPeer peer)
        {
            bool leaveEmpty = Plugin.LeaveEmptyCorpse != null && Plugin.LeaveEmptyCorpse.Value;
            byte tf = (byte)(TypeHostPolicy
                | (s_hostRoomActive ? FlagRoomActive : 0)
                | (leaveEmpty ? FlagLeaveEmptyCorpse : 0));
            SendWirePacket(peer, tf, s_hostPolicyEpoch);
        }

        private static void SendWirePacket(NetPeer peer, byte typeAndFlags, byte epoch)
        {
            if (peer == null) return;
            try
            {
                var writer = new NetDataWriter();
                writer.Put(MsgId);
                writer.Put(ProtocolMagic);
                writer.Put(ProtocolVersion);
                writer.Put(typeAndFlags);
                writer.Put(epoch);
                peer.Send(writer, ChannelNumber, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("send_wire", ex);
            }
        }
    }
}
