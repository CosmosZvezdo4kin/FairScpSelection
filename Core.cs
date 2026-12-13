using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FairScpSelection.Patches;
using FairScpSelection.Structures;
using GameCore;
using HarmonyLib;
using Hints;
using LabApi.Events.Arguments.ServerEvents;
using LabApi.Events.Handlers;
using LabApi.Features;
using LabApi.Features.Wrappers;
using LabApi.Loader;
using LabApi.Loader.Features.Plugins;
using MEC;
using PlayerRoles;
using PlayerRoles.RoleAssign;
using UnityEngine;
#if YASSA
using UserSettings.ServerSpecific;
using Yassa.LabApi.Features;
using Yassa.LabApi.Features.Builders;
using Yassa.LabApi.Interfaces;
using Yassa.LabApi.Models;
#endif
using Logger = LabApi.Features.Console.Logger;
using Version = System.Version;

namespace FairScpSelection;

public class Core : Plugin
{
    public override string Name => "FairScpSelection";
    public override string Description => "Reworked SCP selection system that prioritizes player preferences";
    public override string Author => "CosmosZvezdochkin";
    public override Version Version => new(1, 2, 0);
    public override Version RequiredApiVersion => new(LabApiProperties.CompiledVersion);
    
    internal static Core Singleton;

    internal TicketLoader TicketLoader;
    internal Config Config;
    internal Translation Translation;
    
    internal readonly Dictionary<RoleTypeId, int> RoleLimitations = new();
    internal readonly HashSet<string> ResetTickets = new();
    internal int TargetRolesNumber { get; set; } = -1;
    internal bool ShouldModifyTickets { get; set; } = true;
    internal bool ShouldOrderListByTickets { get; set; } = true;
    internal bool AllowScpOverflow { get; set; }
    
    private readonly Dictionary<string, int> _reservedScpTickets = new();
    private readonly Dictionary<Player, RoleTypeId> _predictedRoles = new();
    private readonly Dictionary<Player, string> _spawnReasons = new();
    private readonly HashSet<string> _modifiedTickets = new();
    private bool _hasValidConfigs;
    private bool _hasValidTranslation;
    private CoroutineHandle _ticketsCoroutine;
    private CoroutineHandle _reservedTicketsCoroutine;
    private CoroutineHandle _lobbyUiCoroutine;
    private Harmony _harmony;
    
#if YASSA
    internal readonly Dictionary<int, RoleTypeId> RandomRole = new();
    internal readonly Dictionary<int, HashSet<int>> ReceivedSettings = new();
    internal OptionNode OptionNode;
#endif
    
    private static string ReservedScpTicketsPath => Path.Combine(FileManager.GetAppFolder(true, true, string.Empty), "ReservedScpTickets.txt");
    
    public override void Enable()
    {
        if (!_hasValidConfigs)
        {
            Logger.Error("Invalid config file!");
            return;
        }

        if (!_hasValidTranslation)
        {
            Logger.Error("Invalid translation file!");
            return;
        }

        if (!PatchMethods())
            return;
        
        TicketLoader ??= new TicketLoader(Config.TicketsDistribution.MaxStorageTime);
        
        AllowScpOverflow = ConfigFile.ServerConfig.GetBool("allow_scp_overflow", false);
        
#if YASSA
        RegisterOptionNode();
#endif
        
        ResetRoleLimitations();
        RegisterEvents();
        
        Singleton = this;
    }

    public override void Disable()
    {
        UnpatchMethods();
        UnregisterEvents();

#if YASSA
        UnregisterOptionNode();
#endif
        
        Dispose();
        
        Singleton = null;
        
        TicketLoader = null;
        Config = null;
        Translation = null;
    }

    public override void LoadConfigs()
    {
        base.LoadConfigs();
        
        _hasValidConfigs = this.TryLoadConfig("config.yml", out Config);
        _hasValidTranslation = this.TryLoadConfig("translation.yml", out Translation);

#if YASSA
        if (_hasValidConfigs && Config != null && Config.YassaFeatures.RolesPreferenceSliders.Remove(RoleTypeId.Destroyed))
            Logger.Warn("\"Destroyed\" is reserved for roles that cannot be spawned (do not use it in the roles_preference_sliders config)");
#endif
    }
    
    private void Dispose()
    {
        TargetRolesNumber = -1;
        ShouldModifyTickets = true;
        ShouldOrderListByTickets = true;
        AllowScpOverflow = ConfigFile.ServerConfig.GetBool("allow_scp_overflow", false);
        
        ResetTickets.Clear();
        
#if YASSA
        RandomRole.Clear();
        ReceivedSettings.Clear();
#endif
        
        _predictedRoles.Clear();
        _spawnReasons.Clear();
        _reservedScpTickets.Clear();
        _modifiedTickets.Clear();
        
        ResetRoleLimitations();

        if (_ticketsCoroutine.IsRunning)
            Timing.KillCoroutines(_ticketsCoroutine);

        if (_reservedTicketsCoroutine.IsRunning)
            Timing.KillCoroutines(_reservedTicketsCoroutine);
        
        if (_lobbyUiCoroutine.IsRunning)
            Timing.KillCoroutines(_lobbyUiCoroutine);
    }

    private void RegisterEvents()
    {
        ServerEvents.RoundRestarted += OnRoundRestarted;
        ServerEvents.WaitingForPlayers += OnWaitingForPlayers;
        ServerEvents.RoundEnded += OnRoundEnded;
    }

    private void UnregisterEvents()
    {
        ServerEvents.RoundRestarted -= OnRoundRestarted;
        ServerEvents.WaitingForPlayers -= OnWaitingForPlayers;
        ServerEvents.RoundEnded -= OnRoundEnded;
    }

    private bool PatchMethods()
    {
        _harmony ??= new Harmony($"{Author}.{Name}.{DateTime.Now.Ticks}");

        try
        {
            _harmony.Patch(
                original: AccessTools.Method(typeof(ScpSpawner), nameof(ScpSpawner.SpawnScps)),
                prefix: new HarmonyMethod(typeof(SpawnScps), nameof(SpawnScps.Prefix)));
        }
        catch (Exception ex)
        {
            Logger.Error($"Error occured while patching methods:\n{ex}");
            return false;
        }
        
        Logger.Info($"Successfully patched {_harmony.GetPatchedMethods()?.Count() ?? 0} method(-s)");
        return true;
    }

    private void UnpatchMethods()
    {
        _harmony?.UnpatchAll();

        _harmony = null;
    }
    
    private void ResetRoleLimitations()
    {
        RoleLimitations.Clear();
        
        foreach (var configRoleLimitation in Config.RoleLimitations)
            RoleLimitations[configRoleLimitation.Key] = configRoleLimitation.Value;
    }

    private void OnRoundRestarted()
    {
        Dispose();
    }

    private void OnWaitingForPlayers()
    {
        if (Config.ReservedScpTickets.IsEnabled)
            ReadReservedScpTicketsFile();
        
        if (!_ticketsCoroutine.IsRunning)
            _ticketsCoroutine = Timing.RunCoroutine(GiveTickets());

        if (Config.LobbyInterface.IsEnabled && !_lobbyUiCoroutine.IsRunning)
            _lobbyUiCoroutine = Timing.RunCoroutine(RunLobbyUi());
    }

    private void OnRoundEnded(RoundEndedEventArgs ev)
    {
        if (!Config.ReservedScpTickets.IsEnabled)
            return;
        
        if (Config.ReservedScpTickets.MinRoundDuration > 0 && Round.Duration.TotalSeconds < Config.ReservedScpTickets.MinRoundDuration)
            return;
        
        if (_reservedTicketsCoroutine.IsRunning)
            Timing.KillCoroutines(_reservedTicketsCoroutine);
        
        File.WriteAllText(ReservedScpTicketsPath, string.Empty);
        
        Logger.Debug("ReservedScpTickets.txt file has been cleared", Config.Debug);
    }

    #region YASSA INTEGRATION
    #if YASSA

    private void RegisterOptionNode()
    {
        var optionNodeBuilder = new OptionNodeBuilder()
            .SetHeader(Translation.YassaFeatures.HeaderSettingName)
            .SetHint(Translation.YassaFeatures.HeaderSettingHint);

        if (Config.YassaFeatures.IsRandomizeButtonEnabled)
            optionNodeBuilder.AddTwoButtonsOption(o => o
                .SetCustomId(SharedConstants.RandomizeRolesPreferencesToggle)
                .SetLabel(Translation.YassaFeatures.RandomizeRolesPreferencesSettingName)
                .SetHint(Translation.YassaFeatures.RandomizeRolesPreferencesSettingHint)
                .SetFirstOption(Translation.YassaFeatures.EnabledOptionName)
                .SetSecondOption(Translation.YassaFeatures.DisabledOptionName)
                .SetIsSecondDefault(true)
                .OnValueReceived(OnValueReceived));

        foreach (var roleTypeId in Config.YassaFeatures.RolesPreferenceSliders.OrderByDescending(x => x.GetTeam()))
        {
            optionNodeBuilder.AddSliderOption(o => o
                .SetCustomId(SharedConstants.RolePreferenceSlider + roleTypeId)
                .SetLabel(string.Format(Translation.YassaFeatures.RolePreferenceSliderName, Extensions.GetRoleTranslation(roleTypeId)))
                .SetHint(string.Format(Translation.YassaFeatures.RolePreferenceSliderHint, Extensions.GetRoleTranslation(roleTypeId)))
                .SetMinValue(0)
                .SetMaxValue(10)
                .SetDefaultValue(0)
                .SetIsInteger(true)
                .OnValueReceived(OnValueReceived));
        }
        
        OptionNode = optionNodeBuilder.Build();
        
        if (OptionNode.Options.Count > 0) 
            OptionsService.Register(OptionNode);
    }

    private void UnregisterOptionNode()
    {
        if (OptionNode != null && OptionNode.Options.Count > 0)
            OptionsService.Unregister(OptionNode);
        
        OptionNode = null;
    }
    
    private void OnValueReceived(Player player, IOption option)
    {
        if (player.IsDestroyed || !player.IsReady)
            return;
        
        if (!ReceivedSettings.ContainsKey(player.PlayerId))
            ReceivedSettings.Add(player.PlayerId, new HashSet<int>());
        
        ReceivedSettings[player.PlayerId].Add(option.Id);

        if (option.CustomId == SharedConstants.RandomizeRolesPreferencesToggle && ServerSpecificSettingsSync.TryGetSettingOfUser(player.ReferenceHub, option.Id, out SSTwoButtonsSetting twoButtonsSetting))
        {
            if (twoButtonsSetting.SyncIsA)
            {
                if (RandomRole.TryGetValue(player.PlayerId, out var previousRandomRole))
                    RandomRole[player.PlayerId] = RoleLimitations.Select(x => x.Key).Where(x => x.CanSpawn() && x != previousRandomRole).GetRandomElement();
                else
                    RandomRole[player.PlayerId] = RoleLimitations.Select(x => x.Key).Where(x => x.CanSpawn()).GetRandomElement();
            }
            else
                RandomRole.Remove(player.PlayerId);
        }
    }
    
    #endif
    #endregion

    #region RESERVED SCP TICKETS
    
    internal void WriteReservedScpTicketsFile(string content)
    {
        if (!Config.ReservedScpTickets.IsEnabled)
            return;
        
        if (_reservedTicketsCoroutine.IsRunning)
            Timing.KillCoroutines(_reservedTicketsCoroutine);
        
        _reservedTicketsCoroutine = Timing.RunCoroutine(SaveReservedTickets(content));
    }
    
    private void ReadReservedScpTicketsFile()
    {
        if (!File.Exists(ReservedScpTicketsPath))
        {
            File.WriteAllText(ReservedScpTicketsPath, string.Empty);
            return;
        }

        var textLines = File.ReadAllLines(ReservedScpTicketsPath);

        foreach (var line in textLines.Where(x => !string.IsNullOrEmpty(x.Trim())))
        {
            var arguments = line.Split(';');
            
            if (arguments.Length != 2)
                continue;
            
            var userId = arguments[0];
            
            if (!int.TryParse(arguments[1], out var tickets))
                continue;
            
            _reservedScpTickets[userId] = tickets;
        }
        
        File.WriteAllText(ReservedScpTicketsPath, string.Empty);
        
        Logger.Debug("ReservedScpTickets.txt file has been cleared", Config.Debug);
    }
    
    #endregion
    
    #region LOBBY UI
    
    private string FormatUiText(string input, Player player)
    {
        var minTickets = Mathf.Max(Config.TicketsDistribution.MinTickets, 0);
        var maxTickets = Mathf.Max(Config.TicketsDistribution.MaxTickets, 0);
        
        var tickets = minTickets.ToString();

        if (TicketLoader.TicketsEntries.TryGetValue(player.UserId, out var ticketsEntry))
            tickets = Mathf.Clamp(ticketsEntry.Tickets, minTickets, maxTickets).ToString();
        
        var hasPredictedRole = _predictedRoles.TryGetValue(player, out var predictedRole);
        
        var bufferTeammates = new Dictionary<RoleTypeId, int>();
        
        string predictedResult;
        var predictedTeammates = Translation.LobbyUiNoData;

        var canSeeTeammates = Config.LobbyInterface.ShowRolesTeammatesWhitelist.Contains(predictedRole) ||
                              Config.LobbyInterface.ShowTeamTeammatesWhitelist.Contains(predictedRole.GetTeam()) ||
                              Config.LobbyInterface.ShowFactionTeammatesWhitelist.Contains(predictedRole.GetFaction());

        if (!hasPredictedRole)
        {
            predictedResult = Translation.LobbyUiNoPredictedRole;
        }
        else if (!predictedRole.IsAlive())
        {
            predictedResult = Extensions.GetRoleTranslation(predictedRole);
        }
        else
        {
            predictedResult = Extensions.GetRoleTranslation(predictedRole);
            
            if (canSeeTeammates && _predictedRoles.Count(kvp => kvp.Value.IsAlive()) > 1)
            {
                foreach (var roleType in _predictedRoles.Where(kvp => kvp.Value.IsAlive() && kvp.Key != player && kvp.Value.GetFaction() == predictedRole.GetFaction()).Select(kvp => kvp.Value))
                {
                    if (!bufferTeammates.ContainsKey(roleType))
                        bufferTeammates[roleType] = 0;
                    
                    bufferTeammates[roleType]++;
                }
                
                predictedTeammates = string.Join(", ", bufferTeammates.Select(kvp => $"{Extensions.GetRoleTranslation(kvp.Key)} {(kvp.Value > 1 ? $"(x{kvp.Value})" : string.Empty)}"));
            }
        }
        
        return input
            .Replace("{ScpTickets}", tickets)
            .Replace("{PredictedRole}", predictedResult)
            .Replace("{PredictedTeammates}", predictedTeammates)
            .Replace("{SpawnReason}", _spawnReasons.TryGetValue(player, out var spawnReason) ? spawnReason : string.Empty);
    }
    
    #endregion

    #region COROUTINES
    
    private IEnumerator<float> GiveTickets()
    {
        var ticketsPerRound = Mathf.Max(Config.TicketsDistribution.TicketsPerRound, 0);
        var minTickets = Mathf.Max(Config.TicketsDistribution.MinTickets, 0);
        var maxTickets = Mathf.Max(Config.TicketsDistribution.MaxTickets, 0);
        
        var maxRoundDuration = Mathf.Max(Config.TicketsDistribution.MaxRoundDuration, 0);
        
        while (RoundSummary.singleton == null || TicketLoader == null || !TicketLoader.IsReady)
            yield return Timing.WaitForOneFrame;

        while (!Round.IsRoundStarted && !Round.IsRoundEnded)
        {
            if (!_reservedScpTickets.Any() || TicketLoader.IsBusy)
            {
                yield return Timing.WaitForOneFrame;
                continue;
            }

            var restoredCount = 0;

            foreach (var kvp in new Dictionary<string, int>(_reservedScpTickets))
            {
                var tickets = Mathf.Clamp(kvp.Value + ticketsPerRound, minTickets + ticketsPerRound, maxTickets);
                
                if (!TicketLoader.TryModifyTickets(kvp.Key, tickets))
                    continue;
                
                restoredCount++;
                _reservedScpTickets.Remove(kvp.Key);
            }

            if (restoredCount < 1)
                continue;
            
            while (!TicketLoader.TrySaveEntries())
                yield return Timing.WaitForOneFrame;
            
            Logger.Debug($"Restored SCP tickets for {restoredCount} player(s)", Config.Debug);
        }
        
        RoundIsInProgress:
        while (Round.IsRoundInProgress)
        {
            if (maxRoundDuration > 0 && Round.Duration.TotalSeconds > maxRoundDuration)
                yield break;
            
            if (TicketLoader.IsBusy || !ShouldModifyTickets)
            {
                yield return Timing.WaitForOneFrame;
                continue;
            }
            
            var hasChanges = false;

            foreach (var userId in new HashSet<string>(ResetTickets))
            {
                var prevTickets = 0;
                
                if (TicketLoader.TicketsEntries.TryGetValue(userId, out var ticketEntry))
                    prevTickets = ticketEntry.Tickets;
                
                if (!TicketLoader.TryModifyTickets(userId, minTickets))
                    continue;
                
                _modifiedTickets.Add(userId);
                ResetTickets.Remove(userId);
                
                hasChanges = true;
                
                if (Player.TryGet(userId, out var player) && !player.IsDestroyed && player.IsReady && player.IsPlayer)
                    player.SendConsoleMessage($"[FairScpSelection]\nThe number of your SCP tickets has been changed ({prevTickets} -> {minTickets})", "white");
            }
                
            foreach (var player in Player.List.Where(x => !x.IsDestroyed && x.IsReady && !x.IsHost && (x.IsPlayer || Config.DummyMode) && !_modifiedTickets.Contains(x.UserId)))
            {
                var prevTickets = minTickets;
                
                if (TicketLoader.TicketsEntries.TryGetValue(player.UserId, out var ticketEntry))
                    prevTickets = Mathf.Max(ticketEntry.Tickets, minTickets);
                
                var tickets = Mathf.Clamp(prevTickets + ticketsPerRound, minTickets, maxTickets);

                if (!TicketLoader.TryModifyTickets(player.UserId, tickets))
                    continue;

                _modifiedTickets.Add(player.UserId);
                
                hasChanges = true;
                
                player.SendConsoleMessage($"[FairScpSelection]\nThe number of your SCP tickets has been changed ({prevTickets} -> {tickets})", "white");
            }
            
            if (hasChanges)
                while (!TicketLoader.TrySaveEntries())
                    yield return Timing.WaitForOneFrame;
            
            yield return Timing.WaitForSeconds(10);
        }

        while (Round.IsRoundEnded)
            yield return Timing.WaitForOneFrame;
        
        goto RoundIsInProgress;
    }

    private IEnumerator<float> SaveReservedTickets(string content)
    {
        while (RoundSummary.singleton == null || !ShouldModifyTickets)
            yield return Timing.WaitForOneFrame;
        
        Logger.Debug("Saving ReservedScpTickets.txt ...", Config.Debug);
        
        File.WriteAllText(ReservedScpTicketsPath, content);
    }
    
    private IEnumerator<float> RunLobbyUi()
    {
        if (!Config.LobbyInterface.IsEnabled)
            yield break;
        
        var coroutineDelay = Mathf.Max(Config.LobbyInterface.CoroutineDelay, 0);
        var hintDuration = Mathf.Max(Config.LobbyInterface.HintDuration, 0.1f);
        
        while (RoundSummary.singleton == null || TicketLoader == null || !TicketLoader.IsReady)
            yield return Timing.WaitForOneFrame;

        while (!Round.IsRoundStarted)
        {
            _predictedRoles.Clear();
            _spawnReasons.Clear();

            var playersCount = Extensions.GetPlayersCount();

            var targetRolesNumber = Extensions.GetTargetRolesNumber(playersCount);
            
            var predictedRoles = Extensions.PredictSpawnRoles(TicketLoader.TicketsEntries, targetRolesNumber, out var spawnReason);
                
            foreach (var kvp in predictedRoles)
                _predictedRoles[kvp.Key] = kvp.Value;
            
            foreach (var kvp in spawnReason)
                _spawnReasons[kvp.Key] = kvp.Value;
            
            // FadeInAndOut(1,1,1) effect prevents hint transparency bug
            
            foreach (var player in Player.List.Where(x => !x.IsDestroyed && x.IsReady && x.IsPlayer))
                player.SendHint(FormatUiText(Translation.LobbyUiHintText, player), HintEffectPresets.FadeInAndOut(1, 1, 1), hintDuration);
            
            if (coroutineDelay > 0)
                yield return Timing.WaitForSeconds(coroutineDelay);
            else
                yield return Timing.WaitForOneFrame;
        }
    }
    
    #endregion
}