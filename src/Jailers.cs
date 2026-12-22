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
}
