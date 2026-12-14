using System.Text.Json;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;

namespace RepServer;

public sealed partial class RepServerPlugin
{
    private sealed record WeaponAmmo(string Id, int Clip, int Reserve);
    private Dictionary<string, WeaponAmmo> weaponAmmo = new(StringComparer.Ordinal);

    private void LoadWeaponAmmo()
    {
        var path = Environment.GetEnvironmentVariable("REPSERVER_WEAPONS") ?? "/opt/repserver/weapons.json";
        try
        {
            var items = JsonSerializer.Deserialize<WeaponAmmo[]>(File.ReadAllText(path), TrackerJson) ?? [];
            weaponAmmo = items.Where(item => item.Clip > 0 && item.Reserve >= 0 && BuyItemName.IsMatch(item.Id))
                .ToDictionary(item => "weapon_" + item.Id, StringComparer.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Console.Error.WriteLine($"[RepServer] Could not load the weapon ammo settings: {error.Message}");
        }

        if (weaponAmmo.Count != 0)
            RegisterListener<Listeners.OnEntitySpawned>(ApplyWeaponAmmo);
    }

    private void ApplyWeaponAmmo(CEntityInstance entity)
    {
        if (!weaponAmmo.TryGetValue(entity.DesignerName, out var ammo))
            return;

        var index = (int)entity.Index;
        var designerName = entity.DesignerName;
        Server.NextFrame(() =>
        {
            if (Utilities.GetEntityFromIndex<CBasePlayerWeapon>(index) is not { IsValid: true } weapon ||
                weapon.DesignerName != designerName || weapon.VData is not { } data)
                return;

            // The VData is shared by every weapon of this type, so reloads also fill to the new size.
            data.MaxClip1 = ammo.Clip;
            data.DefaultClip1 = ammo.Clip;
            new CCSWeaponBaseVData(data.Handle).PrimaryReserveAmmoMax = ammo.Reserve;

            weapon.Clip1 = ammo.Clip;
            Utilities.SetStateChanged(weapon, "CBasePlayerWeapon", "m_iClip1");
            weapon.ReserveAmmo[0] = ammo.Reserve;
            Utilities.SetStateChanged(weapon, "CBasePlayerWeapon", "m_pReserveAmmo");
        });
    }
}
