using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;

namespace RepServer;

public sealed partial class RepServerPlugin
{
    private static readonly int[] EarlyMilestoneTargets = [10, 25];
    private const int MilestoneInterval = 50;
    private const int TenKillRoundThreshold = 10;
    private sealed record MilestoneStyle(string Label, string Heading, char Color);
    private static readonly MilestoneStyle BotMilestone = new("Bot kills", "BOT KILL MILESTONE", ChatColors.Green);
    private static readonly MilestoneStyle MolotovMilestone = new("Molotov/incendiary kills", "MOLOTOV / INCENDIARY KILL MILESTONE", ChatColors.Red);
    private static readonly MilestoneStyle GrenadeMilestone = new("HE grenade kills", "HE GRENADE KILL MILESTONE", ChatColors.LightBlue);
    private static readonly MilestoneStyle PistolMilestone = new("Pistol kills", "PISTOL KILL MILESTONE", ChatColors.LightPurple);
    private static readonly MilestoneStyle MvpMilestone = new("Round MVPs", "MVP MILESTONE", ChatColors.Gold);
    private static readonly MilestoneStyle TenKillMilestone = new("10+ kill rounds", "10+ KILL ROUND MILESTONE", ChatColors.Magenta);
    private readonly List<(MilestoneStyle Style, string Message)> pendingMilestones = new();

    private enum KillWeapon { Other, Molotov, Grenade, Pistol }

    private void ShowLifetimeStats(CCSPlayerController? player, string[] _, Action<string> reply)
    {
        var stats = GetPersonalTrackerStats(player, reply);
        if (stats is null)
            return;

        reply(FormattableString.Invariant(
            $"[Stats] Lifetime | Kills: {stats.Kills:N0} | Deaths: {stats.Deaths:N0} | Assists: {stats.Assists:N0} | HS: {stats.Headshots:N0} ({stats.HeadshotPercentage}%)"));
        reply(FormattableString.Invariant(
            $"[Stats] Aces: {stats.Aces:N0} | 1v5+ clutches: {stats.Clutches:N0} | Defuses: {stats.Defuses:N0} | MVPs: {stats.Mvps:N0} | 10+ kill rounds: {stats.TenKillRounds:N0}"));
    }

    private void ShowKillMilestones(CCSPlayerController? player, string[] _, Action<string> reply)
    {
        var stats = GetPersonalTrackerStats(player, reply);
        if (stats is null)
            return;

        reply(FormattableString.Invariant(
            $" {ChatColors.Gold}[Milestones]{ChatColors.Default} Targets: {string.Join(", ", EarlyMilestoneTargets)}, then every {MilestoneInterval:N0}. Your first 10+ kill round is also a milestone."));
        foreach (var (style, total) in new[]
        {
            (BotMilestone, stats.BotKills), (MolotovMilestone, stats.MolotovKills),
            (GrenadeMilestone, stats.GrenadeKills), (PistolMilestone, stats.PistolKills),
            (MvpMilestone, stats.Mvps)
        })
            reply(FormatMilestoneProgress(style, total));
        reply(FormatMilestoneProgress(TenKillMilestone, stats.TenKillRounds, includeFirst: true));
    }

    private TrackerStats? GetPersonalTrackerStats(CCSPlayerController? player, Action<string> reply)
    {
        if (player is null || !IsHuman(player) || !TrackerSteamId.IsMatch(SteamKey(player)))
        {
            reply("[Tracker] Join the server with an authenticated Steam account to see your stats.");
            return null;
        }

        return trackerHistory.Players.GetValueOrDefault(SteamKey(player)) ?? new TrackerStats { Name = player.PlayerName };
    }

    private static KillWeapon ClassifyKillWeapon(string weapon)
    {
        if (weapon.StartsWith("weapon_", StringComparison.Ordinal))
            weapon = weapon[7..];
        return weapon switch
        {
            "inferno" or "molotov" or "incgrenade" => KillWeapon.Molotov,
            "hegrenade" => KillWeapon.Grenade,
            "glock" or "hkp2000" or "usp_silencer" or "p250" or "deagle" or
                "revolver" or "elite" or "tec9" or "fiveseven" or "cz75a" => KillWeapon.Pistol,
            _ => KillWeapon.Other
        };
    }

    private static void CountWeaponKill(TrackerStats stats, KillWeapon weapon)
    {
        switch (weapon)
        {
            case KillWeapon.Molotov: stats.MolotovKills++; break;
            case KillWeapon.Grenade: stats.GrenadeKills++; break;
            case KillWeapon.Pistol: stats.PistolKills++; break;
        }
    }

    private void AnnounceKillMilestones(RoundClient attacker, RoundClient victim, KillWeapon weapon)
    {
        var stats = trackerHistory.Players[attacker.Id];
        if (victim.Bot)
            AnnounceKillMilestone(attacker, victim, BotMilestone, stats.BotKills);

        switch (weapon)
        {
            case KillWeapon.Molotov:
                AnnounceKillMilestone(attacker, victim, MolotovMilestone, stats.MolotovKills);
                break;
            case KillWeapon.Grenade:
                AnnounceKillMilestone(attacker, victim, GrenadeMilestone, stats.GrenadeKills);
                break;
            case KillWeapon.Pistol:
                AnnounceKillMilestone(attacker, victim, PistolMilestone, stats.PistolKills);
                break;
        }
    }

    private static bool IsMilestone(int total, bool includeFirst = false) =>
        total > 0 && (includeFirst && total == 1 || EarlyMilestoneTargets.Contains(total) || total % MilestoneInterval == 0);

    private static string FormatMilestoneProgress(MilestoneStyle style, int total, bool includeFirst = false)
    {
        var earlyTarget = EarlyMilestoneTargets.FirstOrDefault(target => target > total);
        var next = includeFirst && total == 0 ? 1 :
            earlyTarget > 0 ? earlyTarget : ((long)total / MilestoneInterval + 1) * MilestoneInterval;
        return FormattableString.Invariant(
            $" {style.Color}{style.Label}{ChatColors.Default}: {total:N0} | Next: {ChatColors.Gold}{next:N0}{ChatColors.Default}");
    }

    private void AnnounceKillMilestone(RoundClient attacker, RoundClient victim, MilestoneStyle style, int kills)
    {
        if (IsMilestone(kills))
            QueueTrackerMilestone(style, FormattableString.Invariant(
                $" {ChatColors.Green}{attacker.Name}{ChatColors.Default} reached {ChatColors.Gold}{kills:N0}{ChatColors.Default} kills! Milestone victim: {ChatColors.LightBlue}{victim.Name}{ChatColors.Default}"));
    }

    private void AnnounceTenKillRoundMilestone(RoundClient player, int kills)
    {
        var total = trackerHistory.Players[player.Id].TenKillRounds;
        if (!IsMilestone(total, includeFirst: true))
            return;
        var message = total == 1
            ? $" {ChatColors.Green}{player.Name}{ChatColors.Default} played their first 10+ kill round with {ChatColors.Gold}{kills} kills!{ChatColors.Default}"
            : FormattableString.Invariant(
                $" {ChatColors.Green}{player.Name}{ChatColors.Default} reached {ChatColors.Gold}{total:N0}{ChatColors.Default} rounds with 10+ kills, with {ChatColors.Gold}{kills}{ChatColors.Default} this round!");
        QueueTrackerMilestone(TenKillMilestone, message);
    }

    private void QueueTrackerMilestone(MilestoneStyle style, string message)
    {
        FlushTracker();
        pendingMilestones.Add((style, message));
    }

    private void PublishQueuedMilestones()
    {
        foreach (var (style, message) in pendingMilestones)
            PrintTrackerMilestone(style, message);
        pendingMilestones.Clear();
    }

    private static void PrintTrackerMilestone(MilestoneStyle style, string message)
    {
        Server.PrintToChatAll($" {style.Color}=== {style.Heading} ==={ChatColors.Default}");
        Server.PrintToChatAll(message);
    }
}
