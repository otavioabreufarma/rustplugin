using Oxide.Core;
using Oxide.Core.Configuration;
using Oxide.Core.Libraries.Covalence;
using UnityEngine;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Oxide.Plugins
{
    [Info("DMark", "CLT Rustico", "1.1.0")]
    [Description("Marcação de entidades com linhas visuais (OBB) para demolição administrativa")]
    public class DMark : RustPlugin
    {
        #region CONFIG

        private PluginConfig config;

        private class PluginConfig
        {
            public GeneralSettings General = new GeneralSettings();
            public PermissionSettings Permissions = new PermissionSettings();
            public ChatSettings Chat = new ChatSettings();
            public VisualSettings Visual = new VisualSettings();
            public DiscordSettings DiscordWebhook = new DiscordSettings();
        }

        private class GeneralSettings
        {
            public int MaxMarksPerPlayer = 10;
            public int MarkTimeoutSeconds = 10;
        }

        private class PermissionSettings
        {
            public string UsePermission = "dmark.use";
        }

        private class ChatSettings
        {
            public string Prefix = "[DMARK]";
            public string PrefixColor = "#d67c2c";
            public string MessageColor = "#ffffff";
            public string SuccessColor = "#4caf50";
            public string ErrorColor = "#f44336";
        }

        private class VisualSettings
        {
            public float LineDuration = 10f;
            public float[] LineColor = { 1f, 0f, 0f };
        }

        private class DiscordSettings
        {
            public bool Enabled = true;
            public string WebhookUrl = "COLE_AQUI_SEU_WEBHOOK";
            public int SendIntervalMinutes = 60;
            public int EmbedColor = 14423100;
        }

        protected override void LoadDefaultConfig()
        {
            config = new PluginConfig();
            SaveConfig();
        }

        protected override void LoadConfig()
        {
            base.LoadConfig();
            try
            {
                config = Config.ReadObject<PluginConfig>();
                if (config == null) throw new Exception();
            }
            catch
            {
                PrintWarning("Config inválida, recriando padrão.");
                LoadDefaultConfig();
            }
        }

        protected override void SaveConfig() => Config.WriteObject(config, true);

        #endregion

        #region DATA

        private DynamicConfigFile dataFile;
        private Dictionary<ulong, List<MarkedEntity>> markedEntities = new Dictionary<ulong, List<MarkedEntity>>();
        private Dictionary<ulong, int> playerCodes = new Dictionary<ulong, int>();
        private int nextCode = 1;

        private class MarkedEntity
        {
            public ulong EntityId;
            public string ShortName;
            public DateTime MarkedAt;
        }

        private class PluginData
        {
            public Dictionary<ulong, List<MarkedEntity>> MarkedEntities = new Dictionary<ulong, List<MarkedEntity>>();
            public Dictionary<ulong, int> PlayerCodes = new Dictionary<ulong, int>();
            public int NextCode = 1;
        }

        private void SaveData()
        {
            dataFile.WriteObject(new PluginData
            {
                MarkedEntities = markedEntities,
                PlayerCodes = playerCodes,
                NextCode = nextCode
            });
        }

        private void LoadData()
        {
            try
            {
                var data = dataFile.ReadObject<PluginData>();
                markedEntities = data?.MarkedEntities ?? new Dictionary<ulong, List<MarkedEntity>>();
                playerCodes = data?.PlayerCodes ?? new Dictionary<ulong, int>();
                nextCode = Math.Max(1, data?.NextCode ?? 1);
            }
            catch
            {
                // Compatibilidade com versões antigas (somente markedEntities no arquivo)
                markedEntities = dataFile.ReadObject<Dictionary<ulong, List<MarkedEntity>>>() ?? new Dictionary<ulong, List<MarkedEntity>>();
                playerCodes = new Dictionary<ulong, int>();
                nextCode = 1;
            }

            RebuildCodesFromMarks();
            SaveData();
        }

        #endregion

        #region RUNTIME

        private HashSet<ulong> activeMarkers = new HashSet<ulong>();
        private Dictionary<ulong, Timer> markTimers = new Dictionary<ulong, Timer>();
        private int lastPendingCount = -1;

        #endregion

        #region HOOKS

        private void Init()
        {
            permission.RegisterPermission(config.Permissions.UsePermission, this);
            dataFile = Interface.Oxide.DataFileSystem.GetFile("DMark_Data");
            LoadData();
        }

        private void OnServerInitialized()
        {
            CleanupInvalidEntities();

            if (config.DiscordWebhook.Enabled)
                timer.Every(config.DiscordWebhook.SendIntervalMinutes * 60, SendDiscordWebhook);
        }

        private void Unload() => SaveData();

        private void OnPlayerDisconnected(BasePlayer player, string reason)
        {
            activeMarkers.Remove(player.userID);

            if (markTimers.TryGetValue(player.userID, out var t))
            {
                t.Destroy();
                markTimers.Remove(player.userID);
            }
        }

        object OnHammerHit(BasePlayer player, HitInfo info)
        {
            if (player == null || info?.HitEntity == null) return null;
            if (!activeMarkers.Contains(player.userID)) return null;

            BaseEntity entity = info.HitEntity as BaseEntity;
            if (entity == null || entity.IsDestroyed || entity.net == null) return null;

            if (!IsOwner(player, entity))
            {
                ChatError(player, "Você só pode marcar entidades que você construiu.");
                return null;
            }

            if (!markedEntities.TryGetValue(player.userID, out var list))
                markedEntities[player.userID] = list = new List<MarkedEntity>();

            ulong netId = entity.net.ID.Value;

            // TOGGLE: desmarcar
            var existing = list.FirstOrDefault(e => e.EntityId == netId);
            if (existing != null)
            {
                list.Remove(existing);
                if (list.Count == 0)
                    ReleasePlayerCode(player.userID);

                SaveData();
                ChatMessage(player, "❌ Entidade desmarcada.");
                return null;
            }

            if (list.Count >= config.General.MaxMarksPerPlayer)
            {
                ChatError(player, $"Limite máximo atingido ({config.General.MaxMarksPerPlayer}).");
                return null;
            }

            int code = EnsurePlayerCode(player.userID);

            list.Add(new MarkedEntity
            {
                EntityId = netId,
                ShortName = entity.ShortPrefabName,
                MarkedAt = DateTime.Now
            });

            SaveData();
            ResetTimer(player);

            DrawEntityOutline(player, entity, config.Visual.LineDuration);

            ChatSuccess(player, $"✔ Entidade marcada ({list.Count}/{config.General.MaxMarksPerPlayer}) | Código: {code}");
            return null;
        }

        #endregion

        #region VISUAL (OBB)

        private void DrawEntityOutline(BasePlayer player, BaseEntity entity, float duration)
        {
            OBB obb = entity.WorldSpaceBounds();

            Vector3 c = obb.position;
            Vector3 e = obb.extents;
            Quaternion r = obb.rotation;

            Vector3[] local =
            {
                new Vector3(-e.x,-e.y,-e.z),
                new Vector3(e.x,-e.y,-e.z),
                new Vector3(e.x,-e.y,e.z),
                new Vector3(-e.x,-e.y,e.z),
                new Vector3(-e.x,e.y,-e.z),
                new Vector3(e.x,e.y,-e.z),
                new Vector3(e.x,e.y,e.z),
                new Vector3(-e.x,e.y,e.z)
            };

            Vector3[] p = local.Select(v => c + r * v).ToArray();

            int[,] l =
            {
                {0,1},{1,2},{2,3},{3,0},
                {4,5},{5,6},{6,7},{7,4},
                {0,4},{1,5},{2,6},{3,7}
            };

            Color color = new Color(
                config.Visual.LineColor[0],
                config.Visual.LineColor[1],
                config.Visual.LineColor[2]
            );

            for (int i = 0; i < l.GetLength(0); i++)
            {
                player.SendConsoleCommand(
                    "ddraw.line",
                    duration,
                    color,
                    p[l[i, 0]],
                    p[l[i, 1]]
                );
            }
        }

        private void RedrawPlayerMarks(BasePlayer player)
        {
            if (!markedEntities.TryGetValue(player.userID, out var list)) return;

            foreach (var mark in list)
            {
                BaseEntity ent = BaseNetworkable.serverEntities.Find(new NetworkableId(mark.EntityId)) as BaseEntity;

                if (ent != null && !ent.IsDestroyed)
                    DrawEntityOutline(player, ent, config.Visual.LineDuration);
            }
        }

        #endregion

        #region COMMANDS PLAYER

        [ChatCommand("dmark")]
        private void CmdDMark(BasePlayer player, string command, string[] args)
        {
            if (!permission.UserHasPermission(player.UserIDString, config.Permissions.UsePermission))
            {
                ChatError(player, "Você não tem permissão.");
                return;
            }

            if (activeMarkers.Contains(player.userID))
            {
                ChatError(player, "Modo de marcação já está ativo.");
                return;
            }

            activeMarkers.Add(player.userID);
            ResetTimer(player);

            RedrawPlayerMarks(player);

            if (markedEntities.TryGetValue(player.userID, out var list) && list.Count > 0)
            {
                int code = EnsurePlayerCode(player.userID);
                ChatMessage(player, $"Modo de marcação ativado. Use o martelo para marcar/desmarcar. Seu código atual: {code}");
                return;
            }

            ChatMessage(player, "Modo de marcação ativado. Use o martelo para marcar/desmarcar.");
        }

        [ChatCommand("dlist")]
        private void CmdDListPlayer(BasePlayer player, string command, string[] args)
        {
            if (!permission.UserHasPermission(player.UserIDString, config.Permissions.UsePermission))
            {
                ChatError(player, "Você não tem permissão.");
                return;
            }

            if (!markedEntities.TryGetValue(player.userID, out var list) || list.Count == 0)
            {
                ChatMessage(player, "Você não possui marcações pendentes.");
                return;
            }

            int code = EnsurePlayerCode(player.userID);
            ChatMessage(player, $"📋 Suas marcações (código {code}):");
            int i = 1;
            foreach (var m in list)
                ChatMessage(player, $"{i++}. {m.ShortName} - {m.MarkedAt:dd/MM HH:mm}");
        }

        #endregion

        #region COMMANDS CONSOLE

        [ConsoleCommand("dlist")]
        private void CmdConsoleList(ConsoleSystem.Arg arg)
        {
            if (!IsAdmin(arg)) return;

            CleanupInvalidEntities();

            if (markedEntities.Count == 0)
            {
                Puts("[DMARK] Nenhuma demolição pendente.");
                return;
            }

            Puts("[DMARK] Pendências de demolição:");
            foreach (var pair in markedEntities)
            {
                int code = EnsurePlayerCode(pair.Key);
                var player = covalence.Players.FindPlayerById(pair.Key.ToString());
                Puts($"Código: {code} | SteamID: {pair.Key} | Jogador: {player?.Name ?? "Desconhecido"}");

                foreach (var e in pair.Value)
                    Puts($" - {e.ShortName} | {e.MarkedAt:dd/MM HH:mm}");
            }
        }

        [ConsoleCommand("d")]
        private void CmdConsoleDemolish(ConsoleSystem.Arg arg)
        {
            if (!IsAdmin(arg) || arg.Args == null || arg.Args.Length == 0) return;
            if (!int.TryParse(arg.Args[0], out var code) || code <= 0) return;

            var steamId = GetSteamIdByCode(code);
            if (steamId == 0 || !markedEntities.TryGetValue(steamId, out var list)) return;

            int removed = 0;
            foreach (var mark in list)
            {
                var ent = BaseNetworkable.serverEntities.Find(new NetworkableId(mark.EntityId)) as BaseEntity;

                if (ent != null && !ent.IsDestroyed)
                {
                    ent.Kill();
                    removed++;
                }
            }

            markedEntities.Remove(steamId);
            ReleasePlayerCode(steamId);
            SaveData();

            var player = BasePlayer.FindByID(steamId) ?? BasePlayer.FindSleeping(steamId);
            if (player != null)
                ChatSuccess(player, $"🧨 Suas marcações foram demolidas pela administração (código {code}).");

            Puts($"[DMARK] {removed} entidades demolidas do código {code} (SteamID {steamId})");
        }

        #endregion

        #region DISCORD

        private void SendDiscordWebhook()
        {
            CleanupInvalidEntities();

            int total = markedEntities.Sum(x => x.Value.Count);
            if (total == 0 || total == lastPendingCount) return;

            lastPendingCount = total;

            var payload = new
            {
                embeds = new[]
                {
                    new
                    {
                        title = "🧨 Demolições Pendentes Detectadas",
                        description = "Existem entidades marcadas aguardando ação administrativa.",
                        color = config.DiscordWebhook.EmbedColor,
                        fields = new[]
                        {
                            new { name = "📊 Resumo", value = $"Total: {total}\nJogadores: {markedEntities.Count}", inline = false },
                            new { name = "👤 Jogadores", value = string.Join("\n", markedEntities.Select(x => $"#{EnsurePlayerCode(x.Key)} | {x.Key} → {x.Value.Count}")), inline = false },
                            new { name = "🛠️ Comando", value = "`d <codigo>`", inline = false }
                        },
                        footer = new { text = "CLT Rústico • Sistema de Demolição" },
                        timestamp = DateTime.UtcNow.ToString("o")
                    }
                }
            };

            string json = JsonConvert.SerializeObject(payload);

            webrequest.Enqueue(
                config.DiscordWebhook.WebhookUrl,
                json,
                null,
                this,
                Oxide.Core.Libraries.RequestMethod.POST,
                new Dictionary<string, string> { ["Content-Type"] = "application/json" }
            );
        }

        #endregion

        #region HELPERS

        private int EnsurePlayerCode(ulong steamId)
        {
            if (playerCodes.TryGetValue(steamId, out var code))
                return code;

            code = GetNextAvailableCode();
            playerCodes[steamId] = code;
            nextCode = Math.Max(nextCode, code + 1);
            return code;
        }

        private ulong GetSteamIdByCode(int code)
        {
            foreach (var kv in playerCodes)
            {
                if (kv.Value == code)
                    return kv.Key;
            }

            return 0;
        }

        private int GetNextAvailableCode()
        {
            var used = new HashSet<int>(playerCodes.Values);
            for (int i = 1; i < nextCode; i++)
            {
                if (!used.Contains(i))
                    return i;
            }

            return nextCode;
        }

        private void ReleasePlayerCode(ulong steamId)
        {
            if (!playerCodes.Remove(steamId)) return;

            if (playerCodes.Count == 0)
                nextCode = 1;
            else
                nextCode = Math.Max(1, playerCodes.Values.Min());
        }

        private void RebuildCodesFromMarks()
        {
            var validPlayers = new HashSet<ulong>(markedEntities.Where(x => x.Value != null && x.Value.Count > 0).Select(x => x.Key));

            foreach (var steamId in playerCodes.Keys.ToList())
            {
                if (!validPlayers.Contains(steamId))
                    playerCodes.Remove(steamId);
            }

            foreach (var steamId in validPlayers)
                EnsurePlayerCode(steamId);

            nextCode = playerCodes.Count == 0 ? 1 : Math.Max(1, playerCodes.Values.Max() + 1);
        }

        private void ResetTimer(BasePlayer player)
        {
            if (markTimers.TryGetValue(player.userID, out var t))
                t.Destroy();

            markTimers[player.userID] = timer.Once(config.General.MarkTimeoutSeconds, () =>
            {
                activeMarkers.Remove(player.userID);
                ChatMessage(player, "⏱ Modo de marcação finalizado por inatividade.");
            });
        }

        private bool IsOwner(BasePlayer player, BaseEntity entity)
        {
            if (entity.OwnerID == player.userID)
                return true;

            var block = entity as BuildingBlock;
            return block != null && (ulong)block.OwnerID == player.userID;
        }

        private void CleanupInvalidEntities()
        {
            foreach (var pair in markedEntities.ToList())
            {
                pair.Value.RemoveAll(e => BaseNetworkable.serverEntities.Find(new NetworkableId(e.EntityId)) == null);

                if (pair.Value.Count == 0)
                {
                    markedEntities.Remove(pair.Key);
                    ReleasePlayerCode(pair.Key);
                }
            }

            SaveData();
        }

        private bool IsAdmin(ConsoleSystem.Arg arg) =>
            arg.Connection == null || arg.Connection.authLevel >= 2;

        private void ChatMessage(BasePlayer p, string msg) =>
            p.ChatMessage($"<color={config.Chat.PrefixColor}>{config.Chat.Prefix}</color> <color={config.Chat.MessageColor}>{msg}</color>");

        private void ChatSuccess(BasePlayer p, string msg) =>
            p.ChatMessage($"<color={config.Chat.PrefixColor}>{config.Chat.Prefix}</color> <color={config.Chat.SuccessColor}>{msg}</color>");

        private void ChatError(BasePlayer p, string msg) =>
            p.ChatMessage($"<color={config.Chat.PrefixColor}>{config.Chat.Prefix}</color> <color={config.Chat.ErrorColor}>{msg}</color>");

        #endregion
    }
}
