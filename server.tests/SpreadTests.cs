using System.Numerics;
using VlalStrike.Server;
using VlalStrike.Shared;

namespace VlalStrike.Tests;

/// <summary>
/// Спред по оружию. Клиент рисует прицел из UICrosshair: при взятии оружия
/// SetAccuracy переводит твин в Accuracy*1.5, каждый выстрел добавляет
/// FireAccuracy*1.5. Сервер держал один общий пол 5, поэтому AWP или SPAS на
/// сервере стреляли в 8-12 раз кучнее, чем прицел на экране — и боты с ними
/// были лазерами. Здесь проверяется, что серверный конус равен клиентскому.
/// </summary>
internal static class SpreadTests
{
    public static void Register()
    {
        Program.AddTest(("spread: every weapon rests at the cone the client draws (AWP 60, SPAS 67.5, AK 5)", RestConePerWeapon));
        Program.AddTest(("spread: an idle AWP keeps its 5 degree cone for a whole second, not 5 units", AwwConeIsVisible));
        Program.AddTest(("spread: a bot with a sniper rifle is not a laser (cone at 40 m is metres wide)", BotConeIsNotLaser));
        Program.AddTest(("spread: FireAccuracy growth is per weapon and still capped at 90", GrowthIsPerWeapon));
    }

    private static void RestConePerWeapon()
    {
        Check.Near(5f, Room.RestAccuracy(Weapon(1)), 1e-3f, "AK-47 rests at the client floor 5");
        Check.Near(60f, Room.RestAccuracy(Weapon(8)), 1e-3f, "AWP rests at 40 * 1.5");
        Check.Near(75f, Room.RestAccuracy(Weapon(30)), 1e-3f, "R700 rests at 50 * 1.5");
        Check.Near(67.5f, Room.RestAccuracy(Weapon(25)), 1e-3f, "SPAS-12 rests at 45 * 1.5");

        // Smaller is tighter: the knife and pistols must stay tight.
        Check.True(Room.RestAccuracy(Weapon(2)) <= 5.1f, "a pistol is still a tight gun");
    }

    private static void AwwConeIsVisible()
    {
        using Arena a = new(GameMode.TeamDeathmatch, MovementTests.Builder.Flat());
        Player p = a.P;
        WeaponInfo awp = Weapon(8);

        a.Room.SelectWeapon(p, 2, 8, 0, a.Now);
        a.Room.Respawn(p, a.Now);
        // Fire once so the crosshair is above rest, then let it settle.
        p.Accuracy = Room.MaxAccuracy;
        p.AccuracyFrom = Room.MaxAccuracy;
        for (int i = 0; i < 20; i++) a.Step(0.1f, 0.1f);

        Check.Near(60f, p.Accuracy, 1e-2f, "the crosshair settled on the AWP's own cone, not on 5");
        Check.Near(4.40f, Room.MaxSpreadDegrees(awp), 0.15f, "resting AWP cone is ~4.4 degrees");
    }

    private static void BotConeIsNotLaser()
    {
        WeaponInfo awp = Weapon(8);
        // A 5 degree cone at 40 m is a metre-scale circle: a bot cannot put
        // every shot on a head, which is exactly the spread the player has.
        float cone = Room.MaxSpreadDegrees(awp) * MathF.PI / 180f;
        float radius = MathF.Tan(cone) * 40f;
        Check.True(radius > 2.5f, $"the AWP cone at 40 m is {radius:F2} m across, not a laser");
        Check.True(Room.MaxSpreadDegrees(Weapon(1)) < 0.5f, "the AK cone stays sub-degree, so aim still matters");
    }

    private static void GrowthIsPerWeapon()
    {
        using Arena a = new(GameMode.TeamDeathmatch, MovementTests.Builder.Flat());
        Player p = a.P;
        WeaponInfo spas = Weapon(25);
        a.Room.SelectWeapon(p, 2, 25, 0, a.Now);
        a.Room.Respawn(p, a.Now);

        Room.GrowAccuracy(p, spas);
        Check.Near(Room.RestAccuracy(spas) + spas.FireAccuracy * Room.AccuracyScale, p.Accuracy, 1e-3f,
            "one shot grows the cone by the weapon's FireAccuracy * 1.5");
        Check.True(p.Accuracy < Room.MaxAccuracy, "a single shot does not jump to the cap");
    }

    private static WeaponInfo Weapon(int id)
    {
        Check.True(Weapons.TryGet(id, out WeaponInfo w), $"weapon {id} is in the table");
        return w;
    }
}
