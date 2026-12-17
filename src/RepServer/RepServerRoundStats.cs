using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Entities.Constants;
using CounterStrikeSharp.API.Modules.Utils;

namespace RepServer;

public sealed partial class RepServerPlugin
{
    private sealed class RoundStats
    {
        public Dictionary<int, RoundPlayerStats> Players { get; } = new();
        public Dictionary<CsTeam, HashSet<int>> BotsByTeam { get; } = new();
        public float? BombDetonationTime { get; set; }
        public float? BombTimeRemaining { get; set; }
    }

    private sealed class RoundPlayerStats(string name, string? steamId, int startingKills, int startingHeadshots)
    {
        public string Name { get; } = name;
        public string? SteamId { get; } = steamId;
        public CsTeam Team { get; set; }
        public int Kills { get; set; }
        public HashSet<int> OpponentsKilled { get; } = new();
        public int BotKills { get; set; }
        public int Deaths { get; set; }
        public int Assists { get; set; }
        public int Headshots { get; set; }
        public int Damage { get; set; }
        public UtilityStats Molotov { get; } = new();
        public UtilityStats Grenade { get; } = new();
        public int RoundHeadshotPercentage => HeadshotPercentage(Kills, Headshots);

        public int HeadshotPercentageChange =>
            HeadshotPercentage(startingKills + Kills, startingHeadshots + Headshots) -
            HeadshotPercentage(startingKills, startingHeadshots);

        private static int HeadshotPercentage(int kills, int headshots) =>
            kills == 0 ? 0 : (int)Math.Round(100.0 * headshots / kills, MidpointRounding.AwayFromZero);
    }

    private sealed class UtilityStats
    {
        public Dictionary<int, int> DamageByVictim { get; } = new();
        public int Damage { get; set; }
        public int AssistLevelVictims => DamageByVictim.Values.Count(damage => damage >= AssistDamageThreshold);
    }

    // CS2 awards an assist for more than 40 damage to a player someone else kills.
    private const int AssistDamageThreshold = 41;

    private RoundStats? roundStats;

    private void BeginRoundStats(bool liveRound)
    {
        roundStats = IsCompetitiveMode && liveRound ? new() : null;
        if (roundStats is not null)
        {
            CaptureConnectedRoundPlayers();
            foreach (var bot in CurrentBots())
                TrackRoundBot(bot);
        }
    }

    private void CaptureConnectedRoundPlayers()
    {
        foreach (var player in ConnectedHumans())
            GetRoundPlayerStats(player);
    }

    private RoundPlayerStats? GetRoundPlayerStats(CCSPlayerController? player)
    {
        if (roundStats is null || player is null || !IsHuman(player) || player.UserId is not int userId)
            return null;

        if (!roundStats.Players.TryGetValue(userId, out var stats))
        {
            var matchStats = player.ActionTrackingServices?.MatchStats;
            var steamId = SteamKey(player);
            stats = new RoundPlayerStats(player.PlayerName, TrackerSteamId.IsMatch(steamId) ? steamId : null,
                matchStats?.Kills ?? 0, matchStats?.HeadShotKills ?? 0);
            roundStats.Players.Add(userId, stats);
        }
        if (player.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist)
            stats.Team = player.Team;
        return stats;
    }

    private void TrackRoundBot(CCSPlayerController player)
    {
        if (roundStats is not { } round || !player.IsBot || player.UserId is not int userId ||
            player.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist))
            return;

        if (!round.BotsByTeam.TryGetValue(player.Team, out var bots))
        {
            bots = new HashSet<int>();
            round.BotsByTeam.Add(player.Team, bots);
        }
        bots.Add(userId);
    }

    private void TrackRoundSpawn(CCSPlayerController player)
    {
        if (player.IsBot)
            TrackRoundBot(player);
        else
            GetRoundPlayerStats(player);
    }

    private HookResult TrackRoundDeath(EventPlayerDeath death, GameEventInfo _)
    {
        if (roundStats is null || !IsLiveGame())
            return HookResult.Continue;

        var victim = death.Userid;
        if (GetRoundPlayerStats(victim) is { } victimStats)
            victimStats.Deaths++;

        if (victim is { IsValid: true } && death.Attacker is { IsValid: true } attacker &&
            attacker.TeamNum != victim.TeamNum)
        {
            if (GetRoundPlayerStats(attacker) is { } attackerStats)
            {
                attackerStats.Kills++;
                if (victim.UserId is int victimId)
                    attackerStats.OpponentsKilled.Add(victimId);
                if (victim.IsBot && !victim.IsHLTV)
                {
                    TrackRoundBot(victim);
                    attackerStats.BotKills++;
                }
                if (death.Headshot)
                    attackerStats.Headshots++;
            }
            if (GetRoundPlayerStats(death.Assister) is { } assisterStats)
                assisterStats.Assists++;
        }
        return HookResult.Continue;
    }

    private static CPlantedC4? FindPlantedBomb(bool tickingOnly) =>
        Utilities.FindAllEntitiesByDesignerName<CPlantedC4>("planted_c4")
            .FirstOrDefault(bomb => bomb.IsValid && bomb.C4Blow > 0 && (!tickingOnly || bomb.BombTicking));

    private HookResult TrackBombPlant(EventBombPlanted _, GameEventInfo info)
    {
        if (roundStats is { } round && IsLiveGame())
        {
            // The planted entity may finish initializing after bomb_planted.
            Server.NextWorldUpdate(() =>
            {
                if (roundStats == round && IsLiveGame())
                    round.BombDetonationTime = FindPlantedBomb(tickingOnly: true)?.C4Blow;
            });
        }
        return HookResult.Continue;
    }

    private HookResult TrackBombDefuse(EventBombDefused _, GameEventInfo info)
    {
        if (roundStats is { } round && IsLiveGame() &&
            (round.BombDetonationTime ?? FindPlantedBomb(tickingOnly: false)?.C4Blow) is float detonationTime)
            round.BombTimeRemaining = Math.Max(0, detonationTime - Server.CurrentTime);
        return HookResult.Continue;
    }

    private HookResult TrackRoundDamage(EventPlayerHurt hurt, GameEventInfo _)
    {
        // TEMP debug: shows what CS2 reports for each hit, to verify utility weapon names.
        if (hurt.Attacker is { IsValid: true, IsBot: false } debugAttacker)
            debugAttacker.PrintToChat(
                $" [Debug] weapon='{hurt.Weapon}' dmg={hurt.DmgHealth} live={IsLiveGame()} tracking={roundStats is not null}");

        if (roundStats is not null && IsLiveGame() && hurt.Userid is { IsValid: true } victim &&
            hurt.Attacker is { IsValid: true } attacker && attacker.TeamNum != victim.TeamNum &&
            GetRoundPlayerStats(attacker) is { } stats)
        {
            stats.Damage += hurt.DmgHealth;
            var utility = hurt.Weapon switch
            {
                "inferno" or "molotov" or "incgrenade" => stats.Molotov,
                "hegrenade" => stats.Grenade,
                _ => null
            };
            if (utility is not null)
            {
                utility.Damage += hurt.DmgHealth;
                if (victim.UserId is int victimId)
                    utility.DamageByVictim[victimId] = utility.DamageByVictim.GetValueOrDefault(victimId) + hurt.DmgHealth;
            }
        }
        return HookResult.Continue;
    }

    private void QueueRoundStats(EventRoundEnd round)
    {
        if (roundStats is not { } finishedRound || (RoundEndReason)round.Reason == RoundEndReason.GameCommencing ||
            !IsLiveGame())
            return;

        CaptureConnectedRoundPlayers();
        // The final kill and the round result can arrive in the same update.
        Server.NextWorldUpdate(() =>
        {
            if (roundStats != finishedRound || !IsLiveGame())
                return;

            roundStats = null;
            PlayRoundKillSound(finishedRound);
            foreach (var stats in finishedRound.Players.Values.Where(stats => stats.Team is CsTeam.Terrorist or CsTeam.CounterTerrorist))
            {
                var opponent = stats.Team == CsTeam.Terrorist ? CsTeam.CounterTerrorist : CsTeam.Terrorist;
                var opposingBots = finishedRound.BotsByTeam.GetValueOrDefault(opponent)?.Count ?? 0;
                Server.PrintToChatAll(FormatRoundStats(stats, opposingBots));
                if (FormatUtilityStats(stats) is { } utility)
                    Server.PrintToChatAll(utility);
                foreach (var message in UpdateUtilityRecords(stats, opposingBots))
                    Server.PrintToChatAll(message);
            }
            FlushTracker();

            if (finishedRound.BombTimeRemaining is float remaining)
                Server.PrintToChatAll(FormattableString.Invariant(
                    $" {ChatColors.Gold}[Bomb]{ChatColors.Default} Defused with {ChatColors.Green}{remaining:0.00} s{ChatColors.Default} left."));
        });
    }

    private static void PlayRoundKillSound(RoundStats round)
    {
        var sound = SelectRoundKillSound(round);
        if (sound is null)
            return;

        foreach (var player in ConnectedHumans())
            player.ExecuteClientCommand($"play sounds/repserver/{sound}.vsnd");
    }

    private static string? SelectRoundKillSound(RoundStats round)
    {
        HashSet<int> PlayersOn(CsTeam team)
        {
            var players = round.Players.Where(entry => entry.Value.Team == team).Select(entry => entry.Key).ToHashSet();
            if (round.BotsByTeam.TryGetValue(team, out var bots))
                players.UnionWith(bots);
            return players;
        }

        var terrorists = PlayersOn(CsTeam.Terrorist);
        var counterTerrorists = PlayersOn(CsTeam.CounterTerrorist);
        var fewestMissing = int.MaxValue;
        foreach (var stats in round.Players.Values)
        {
            if (stats.Team is not (CsTeam.Terrorist or CsTeam.CounterTerrorist))
                continue;

            var opposingPlayers = stats.Team == CsTeam.Terrorist ? counterTerrorists : terrorists;
            // Count opponents once even if respawns are enabled for a live round.
            var kills = stats.OpponentsKilled.Count(opposingPlayers.Contains);
            if (kills > 0)
                fewestMissing = Math.Min(fewestMissing, opposingPlayers.Count - kills);
        }

        return fewestMissing switch
        {
            0 => "ace",
            1 => "ace-stealer",
            2 => "acestealelele",
            _ => null
        };
    }

    private IEnumerable<string> UpdateUtilityRecords(RoundPlayerStats stats, int opposingBots)
    {
        if (stats.SteamId is not { } steamId || opposingBots <= 0)
            yield break;

        if (!trackerHistory.UtilityRecords.TryGetValue(steamId, out var byBots))
            trackerHistory.UtilityRecords.Add(steamId, byBots = new());
        if (!byBots.TryGetValue(opposingBots, out var records))
            byBots.Add(opposingBots, records = new());

        foreach (var (label, utility, previous, save) in new (string, UtilityStats, UtilityBest?, Action<UtilityBest>)[]
        {
            ("Molotov", stats.Molotov, records.Molotov, best => records.Molotov = best),
            ("HE", stats.Grenade, records.Grenade, best => records.Grenade = best)
        })
        {
            if (utility.Damage <= (previous?.Damage ?? 0))
                continue;
            save(new UtilityBest(utility.Damage, utility.DamageByVictim.Count, TrackerMapKey(), DateTimeOffset.UtcNow));
            trackerDirty = true;
            var was = previous is null ? "first record" : FormattableString.Invariant($"was {previous.Damage}");
            yield return FormattableString.Invariant(
                $" {ChatColors.Gold}[Record]{ChatColors.Default} {stats.Name} | New {label} record vs {opposingBots} bots: {ChatColors.Green}{utility.Damage} dmg{ChatColors.Default} ({was})");
        }
    }

    private void ShowUtilityRecords(CCSPlayerController? player, string[] _, Action<string> reply)
    {
        if (player is null || !IsHuman(player) || !TrackerSteamId.IsMatch(SteamKey(player)))
        {
            reply("[Tracker] Join the server with an authenticated Steam account to see your records.");
            return;
        }
        if (trackerHistory.UtilityRecords.GetValueOrDefault(SteamKey(player)) is not { Count: > 0 } byBots)
        {
            reply("[Utility] No utility records yet. Damage bots with molotovs or HE grenades in a competitive round.");
            return;
        }

        static string Best(UtilityBest? best) =>
            best is null ? "-" : FormattableString.Invariant($"{best.Damage} dmg ({best.Hits} hit)");
        foreach (var (bots, records) in byBots.OrderBy(entry => entry.Key))
            reply(FormattableString.Invariant(
                $" {ChatColors.Gold}[Utility]{ChatColors.Default} vs {bots} bots | Molotov {Best(records.Molotov)} | HE {Best(records.Grenade)}"));
    }

    private static string? FormatUtilityStats(RoundPlayerStats stats)
    {
        static string? Part(string label, UtilityStats utility) =>
            utility.DamageByVictim.Count == 0 && utility.Damage == 0 ? null : FormattableString.Invariant(
                $"{label} {ChatColors.Green}{utility.DamageByVictim.Count}{ChatColors.Default} hit / {ChatColors.Green}{utility.Damage}{ChatColors.Default} dmg / {(utility.AssistLevelVictims > 0 ? ChatColors.Green : ChatColors.Default)}{utility.AssistLevelVictims}{ChatColors.Default} assist dmg");

        var parts = new[] { Part("Molotov", stats.Molotov), Part("HE", stats.Grenade) }.OfType<string>().ToArray();
        return parts.Length == 0 ? null
            : $" {ChatColors.Gold}[Utility]{ChatColors.Default} {stats.Name} | {string.Join(" | ", parts)}";
    }

    private static string FormatRoundStats(RoundPlayerStats stats, int opposingBots)
    {
        static string StatValue<T>(T value, bool reached) =>
            FormattableString.Invariant($"{(reached ? ChatColors.Green : ChatColors.Red)}{value}{ChatColors.Default}");

        var hsChange = stats.HeadshotPercentageChange;
        var hsChangeText = hsChange == 0 ? "+/- 0%" : FormattableString.Invariant($"{hsChange:+0;-0}%");
        var kills = StatValue(stats.Kills, opposingBots > 0 && stats.BotKills * 2 >= opposingBots);
        var deaths = StatValue(stats.Deaths, stats.Deaths == 0);
        var assists = StatValue(stats.Assists, stats.Assists > 0);
        var roundHs = StatValue($"{stats.RoundHeadshotPercentage}%", stats.Kills > 0 && stats.Headshots * 2 >= stats.Kills);
        var totalHsChange = StatValue(hsChangeText, hsChange >= 0);
        var damage = StatValue(stats.Damage, opposingBots > 0 && stats.Damage >= opposingBots * 50);

        return $" {ChatColors.Gold}[Round]{ChatColors.Default} {stats.Name} | K {kills} / D {deaths} / A {assists}" +
            $" | HS {roundHs} ({totalHsChange}) | DMG {damage}";
    }
}
