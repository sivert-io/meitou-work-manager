using Meitou.Simulation;

namespace WorkManager;

// The Recruit mod's jailers, when that mod is loaded too: it leaves a few delegates in the process (see ShareJailers there). Read each time,
// since either mod may load first
static class Jailers
{
    public const int Off = 0, WinOver = 1, Break = 2;   // Recruit's PrisonerMode

    static T? Shared<T>(string name) where T : Delegate => AppDomain.CurrentDomain.GetData("sivert.recruit." + name) as T;

    public static bool Available => Shared<Func<ulong, bool>>("jailer.get") is not null;
    public static bool Has(ulong person) => Shared<Func<ulong, bool>>("jailer.get")?.Invoke(person) ?? false;
    public static void Set(CharacterId person, bool on) => Shared<Action<CharacterId, bool>>("jailer.set")?.Invoke(person, on);

    public static int Mode => Shared<Func<int>>("mode.get")?.Invoke() ?? Off;
    public static void SetMode(int mode) => Shared<Action<int>>("mode.set")?.Invoke(mode);

    // The prisoners in the player's cages. HoursLeft: about how long until they're ready to join, 0 when they are, -1 when they get no closer
    public static IReadOnlyList<(CharacterId Who, string Name, int Mode, bool Approved, bool Out, float Hunger, float Loyalty, float Despair, float HoursLeft)> Prisoners =>
        Shared<Func<IReadOnlyList<(CharacterId, string, int, bool, bool, float, float, float, float)>>>("prisoners.get")?.Invoke() ?? [];

    // Whether a prisoner who is ready waits for the player's yes
    public static bool Asks => Shared<Func<bool>>("asks")?.Invoke() ?? false;
    public static void SetMode(CharacterId prisoner, int mode) => Shared<Action<CharacterId, int>>("prisoner.mode.set")?.Invoke(prisoner, mode);
    public static void Approve(CharacterId prisoner, bool on) => Shared<Action<CharacterId, bool>>("prisoner.approve.set")?.Invoke(prisoner, on);
}
