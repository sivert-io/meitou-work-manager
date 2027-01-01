using Meitou.Simulation;
using Meitou.Simulation.Network;

namespace WorkManager;

// Who a station takes, from the people still free when its turn comes
public enum StationRule
{
    Best,       // highest skill first
    Anyone,     // whoever the skilled stations further down need least
    AtLeast,    // only skill >= threshold, best first
    Below,      // only skill < threshold, best first (a dummy: its cap)
    Lowest,     // lowest skill first (trainees)
    Off,        // nobody is sent here
}

static class Rules
{
    public static readonly StationRule[] All = Enum.GetValues<StationRule>();

    public static string Label(StationRule rule, int threshold) => rule switch
    {
        StationRule.Best => "Highest skill",
        StationRule.Anyone => "Anyone",
        StationRule.AtLeast => $"Skill {threshold}+",
        StationRule.Below => $"Skill below {threshold}",
        StationRule.Lowest => "Lowest skill",
        _ => "Off",
    };
}

// The priority categories the auto plan staffs stations by, in the player's order (food first by default)
public enum Category
{
    Food,        // farms and stoves that make something to eat
    Crops,       // other farms (cotton, hemp) and drinks
    Mining,      // mines
    Refining,    // refineries, furnaces, looms
    Technology,  // research, electrical and robotics benches
    Military,    // weapon, armour and bow smithing, leather
    Other,       // medical kits and everything else
    Training,    // training dummies
}

static class Categories
{
    public static readonly Category[] Default =
        [Category.Food, Category.Crops, Category.Mining, Category.Refining, Category.Technology, Category.Military, Category.Other, Category.Training];

    // One-click orders: each only reorders the categories, so they can still be adjusted after
    public static readonly (string Name, string Tooltip, Category[] Order)[] Presets =
    [
        ("Food first", "Food, then raw materials, technology and gear. Training last",
            [Category.Food, Category.Crops, Category.Mining, Category.Refining, Category.Technology, Category.Military, Category.Other, Category.Training]),
        ("Battle ready", "Weapons, armour and bows first, then training up to each dummy's cap; food after",
            [Category.Military, Category.Training, Category.Food, Category.Mining, Category.Refining, Category.Crops, Category.Technology, Category.Other]),
        ("Technology", "Research and electrical or robotics benches first; food after",
            [Category.Technology, Category.Food, Category.Mining, Category.Refining, Category.Crops, Category.Military, Category.Other, Category.Training]),
    ];

    public static string Label(Category c) => c == Category.Technology ? "Tech" : c.ToString();

    public static string Describe(Category c) => c switch
    {
        Category.Food => "Food: farms, the grain silo and stoves that feed people",
        Category.Crops => "Crops: cotton and hemp farms, and drink stills",
        Category.Mining => "Mining: mines",
        Category.Refining => "Refining: refineries, furnaces and looms",
        Category.Technology => "Tech: research, electrical and robotics benches",
        Category.Military => "Military: weapon, armour and bow smithing, leather",
        Category.Training => "Training: dummies",
        _ => "Other: medical benches and everything else",
    };

    // The order packed 4 bits per category into one int, for the edit command and the save
    public static int Pack(IReadOnlyList<Category> order)
    {
        int packed = 0;
        for (int i = 0; i < order.Count; i++) packed |= (int)order[i] << (4 * i);
        return packed;
    }

    // Null unless it is a full order of every category, each once
    public static Category[]? Unpack(int packed)
    {
        var order = new Category[Default.Length];
        for (int i = 0; i < order.Length; i++) order[i] = (Category)((packed >> (4 * i)) & 0xF);
        return order.Distinct().Count() == order.Length && order.All(Enum.IsDefined) ? order : null;
    }
}

// A station's settings, kept by its building id (stable across saves)
public sealed class StationConfig
{
    public required string Site { get; init; }
    public StationRule Rule { get; set; }
    public int Threshold { get; set; }
    public int Workers { get; set; }
}

// What the window shows, published by the simulation after every solve (read-only on the interface thread)
public sealed record StationView(string Site, string Name, string Skill, bool Dummy, int Cap, int MaxWorkers, StationRule Rule, int Threshold,
    int Workers, IReadOnlyList<(string Name, int Skill)> Assigned)
{
    public bool Auto { get; init; }   // works by itself; Assigned is who brings and fetches
    public string Type { get; init; } = "";     // what it's called in the build menu, when the player gave it another name
    [System.Text.Json.Serialization.JsonIgnore] public string Called => Type.Length > 0 ? $"{Name} ({Type})" : Name;
}

public sealed record PersonView(ulong Id, CharacterId Character, string Name, bool Managed, string Doing)
{
    public bool Builder { get; init; }
    public int Engineering { get; init; }
    public string Squad { get; init; } = "";
    public int SquadId { get; init; }
}

// Who builds and repairs
public enum BuilderMode
{
    Off,     // nobody
    Auto,    // the work manager picks them
    Picked,  // the people the player chose
}

public sealed record WorkView(bool Enabled, bool AutoTrain, bool WeaponXp, bool AutoPlan, bool Supply, IReadOnlyList<StationView> Stations,
    IReadOnlyList<PersonView> People)
{
    public static readonly WorkView Empty = new(true, true, true, true, true, [], []);

    public IReadOnlyList<Category> Categories { get; init; } = WorkManager.Categories.Default;
    public bool Roles { get; init; } = true;
    public BuilderMode Builders { get; init; } = BuilderMode.Auto;
    public bool Building { get; init; }   // there's something to build or repair right now
}

// One edit from the window. Kind picks which fields count
public enum EditKind : byte
{
    Move,       // Site to index A (turns the auto plan off)
    SetRule,    // Site: rule A, threshold B, workers C (turns the auto plan off)
    SetManaged, // Person: A != 0
    SetCategories, // A: the priority order, packed (Categories.Pack)
    SetFlags,   // A bit 0 enabled, bit 1 auto-train, bit 2 weapon XP, bit 3 auto plan, bit 4 keep topped up, bit 5 medic and hauler
    SetBuilders, // A: 0 nobody, else the work manager picks them again
    SetBuilder,  // Person: a builder when A != 0. The builders are the player's pick from then on
}

public sealed record WorkEdit(EditKind Kind, string Site, int A, int B, int C, ulong Person) : SimCommand, IPausedCommand;

sealed class WorkEditCodec : ICommandCodec<WorkEdit>
{
    public void Write(BinaryWriter writer, WorkEdit edit)
    {
        writer.Write((byte)edit.Kind);
        writer.Write(edit.Site);
        writer.Write(edit.A);
        writer.Write(edit.B);
        writer.Write(edit.C);
        writer.Write(edit.Person);
    }

    public WorkEdit Read(BinaryReader reader, long tick)
    {
        var kind = (EditKind)reader.ReadByte();
        if (kind > EditKind.SetBuilder) throw new InvalidDataException("Unknown work manager edit.");
        return new WorkEdit(kind, reader.ReadString(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadUInt64()) { Tick = tick };
    }
}
