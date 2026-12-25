using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.Save;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Player;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Production;

namespace WorkManager;

// The dispatcher. Every 10 seconds of game time, and right after any edit (paused too), it ranks the player's stations, gives each one the best
// free people its rule allows, and replaces each managed character's job list with the result: their station first, then up to three
// backup stations that still have room, then the training dummies they can still learn from. The game's own job system does the work: the
// first job on the list that can run wins, so a blocked station passes them on to the next. While the auto plan is on (the default) it also
// picks the station order, rules and worker counts itself; moving a station or changing its rule turns the auto plan off
sealed class WorkSystem(string? debugPath) : ITickSystem, IModSaveData, IWorldReady, IPausedCommandHandler
{
    const int SolveEveryTicks = 300;
    const int PriorityBackups = 4, SkillBackups = 3, HarvestCrew = 3;
    const int HaulerFrom = 6;           // managed people before one of them only hauls
    const float WeaponXpShare = 0.5f;   // of the dummy's own training rate
    const float SpecialistSkill = 30;
    const float CraftMinSkill = 15;     // the auto plan staffs a highest-skill station only if someone is at least this good at it   // a person at least this good at their best station skill goes there first

    // The skills stations use, for the debug dump
    static readonly StatsEnumerated[] WorkSkills =
    [
        StatsEnumerated.Labouring, StatsEnumerated.Farming, StatsEnumerated.Cooking, StatsEnumerated.Science, StatsEnumerated.Engineering,
        StatsEnumerated.Robotics, StatsEnumerated.SmithingWeapon, StatsEnumerated.SmithingArmour, StatsEnumerated.SmithingBow, StatsEnumerated.Medic,
    ];

    internal static volatile WorkView Published = WorkView.Empty;

    readonly List<StationConfig> _order = [];
    readonly HashSet<ulong> _unmanaged = [];
    bool _enabled = true, _autoTrain = true, _weaponXp = true, _autoPlan = true, _supply = true, _roles = true;
    ulong _medic, _hauler;   // who has the job, 0 for nobody. They keep it until they're gone or unmanaged, so it doesn't hop around
    readonly Dictionary<CharacterId, List<Station>> _fills = [];
    readonly List<Category> _categories = [.. Categories.Default];
    readonly Dictionary<Station, int> _backupLoad = [];   // how many people have each station as a backup this solve, to spread them
    long _nextSolve;

    // The job list each managed person had before the work manager took over, by lasting id, given back when it lets go of them (Managed off, the
    // whole manager off, or away from the base). Null: taken over by a version that didn't keep it, so their list stays as it is
    readonly Dictionary<ulong, List<OwnJob>?> _own = [];
    bool _oldSave;      // the save is from before own jobs were kept
    readonly HashSet<ulong> _wiped = [];    // from a save where medic jobs the player gave someone weren't kept: the ones in _own are missing from their list
    readonly HashSet<ulong> _given = [];    // whose medic jobs came from the medic role, by lasting id, to tell them from the player's own

    // Follows: the lasting id of the character a bodyguard job is on, 0 for none
    readonly record struct OwnJob(TaskType Type, string? Site, Hand Saved, ulong Follows);

    // How far from a station someone can be and still work there. The game itself leaves a job alone from about 6,500
    const float WorkRange = 6000;

    // A station found this solve
    sealed record Station(StationConfig Config, Machine Machine, string Name, Vector3 Position)
    {
        public MachineData Data => Machine.Data;
        public bool Dummy => Data.IsTraining;
        public int Cap => Dummy ? (int)Data.OutputValue : 100;
        public int Max => Math.Max(1, Data.MaxOperators);
        public TaskType Row => Dummy ? TaskType.UseTrainingDummy : TaskType.OperateMachinery;
        public readonly List<Person> Assigned = [];
    }

    sealed record Person(int Slot, CharacterId Id, CharacterCold Cold, ulong Lasting, Vector3 Position)
    {
        public bool Down => Cold.Medical is { Incapacitated: true };
        // Jobs switched off, with a left or a right click: the player wants them for something else, so they get no work until it's on again
        public bool Off => (Cold.Orders & CharacterOrders.Jobs) == 0;
        public bool Near(Station s) => Vector3.DistanceSquared(Position, s.Position) < WorkRange * WorkRange;
        public float Skill(int stat) => stat > 0 && Cold.Stats is { } s ? s.Stored((StatsEnumerated)stat) : 0;
    }

    public void Ready(World world, bool fromSave) => Solve(world);

    public void SlowWorld(World world)
    {
        if (!_enabled) return;
        if (_weaponXp) WeaponXp(world); HaulNotices(world, _farming);
        if (world.Tick >= _nextSolve) Solve(world);
    }

    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        bool edited = false;
        foreach (var command in commands)
        {
            if (command is WorkEdit edit)
            {
                Apply(edit);
                edited = true;
            }
        }
        if (edited) Solve(world);
    }

    void Apply(WorkEdit edit)
    {
        switch (edit.Kind)
        {
            case EditKind.Move:
                _autoPlan = false;
                int from = _order.FindIndex(c => c.Site == edit.Site);
                if (from < 0) return;
                var moved = _order[from];
                _order.RemoveAt(from);
                _order.Insert(Math.Clamp(edit.A, 0, _order.Count), moved);
                break;
            case EditKind.SetRule:
                _autoPlan = false;
                if (_order.Find(c => c.Site == edit.Site) is not { } config) return;
                config.Rule = Enum.IsDefined((StationRule)edit.A) ? (StationRule)edit.A : StationRule.Best;
                config.Threshold = Math.Clamp(edit.B, 0, 100);
                config.Workers = Math.Clamp(edit.C, 0, 64);
                break;
            case EditKind.SetManaged:
                if (edit.A != 0) _unmanaged.Remove(edit.Person);
                else _unmanaged.Add(edit.Person);
                break;
            case EditKind.SetCategories:
                var order = Categories.Unpack(edit.A);
                if (order is null) return;
                _categories.Clear();
                _categories.AddRange(order);
                _autoPlan = true;   // the categories only steer the auto plan, so choosing them turns it on
                break;
            case EditKind.SetFlags:
                _enabled = (edit.A & 1) != 0;
                _autoTrain = (edit.A & 2) != 0;
                _weaponXp = (edit.A & 4) != 0;
                _autoPlan = (edit.A & 8) != 0;
                _supply = (edit.A & 16) != 0;
                _roles = (edit.A & 32) != 0;
                break;
        }
    }

    void Solve(World world)
    {
        _nextSolve = world.Tick + SolveEveryTicks;
        var managed = People(world, out var everyone);
        var stations = Stations(world);
        // Whoever is far from every station (a squad out travelling, or no base yet) keeps their own jobs. Someone knocked out keeps their list,
        // but others take their station and their role until they're up
        var near = managed.Where(p => stations.Exists(p.Near)).ToList();
        var people = near.Where(p => !p.Down && !p.Off).ToList();
        var stores = _roles ? Stores(world, stations) : [];
        PickRoles(people, stations, stores);
        var workers = people.Where(p => p.Lasting != _hauler).ToList();
        if (_autoPlan) stations = Plan(stations, workers);

        if (_oldSave)
        {
            _oldSave = false;
            if (_enabled) foreach (var person in managed) _own[person.Lasting] = null;
        }
        foreach (var person in everyone)
            if (!_enabled || !near.Contains(person)) GiveBack(world, person);

        if (_enabled)
        {
            Assign(stations, workers);
            Supply(stations, workers); _backupLoad.Clear();
            foreach (var person in people)
            {
                var (work, train) = Jobs(person, stations);
                TakeOver(world, person);
                var medical = OwnMedical(person);
                if (person.Lasting == _medic) _given.Add(person.Lasting);
                else _given.Remove(person.Lasting);
                Write(person.Cold, person.Lasting == _medic ? MedicJobs : [.. medical, .. person.Lasting == _hauler ? stores : []], work, train);
            }
        }

        Publish(stations, everyone, managed, near);
    }

    void TakeOver(World world, Person person)
    {
        if (_own.ContainsKey(person.Lasting)) return;
        _own[person.Lasting] = [.. person.Cold.Jobs.Select(j =>
            new OwnJob(j.Type, j.Site, j.Saved, j.Character.IsNone ? 0 : world.LastingIds.GetOrGive(j.Character).Value))];
    }

    // The medic jobs the player gave this person, before or after the work manager took over. They always stay, first in the list. What they add
    // or remove goes into _own too, so it's right when they get their own list back
    List<(TaskType Row, string? Site)> OwnMedical(Person person)
    {
        static bool Medical(TaskType type) => MedicJobs.Exists(m => m.Row == type);
        bool given = _given.Contains(person.Lasting);
        var now = given ? [] : person.Cold.Jobs.Where(j => Medical(j.Type)).ToList();
        if (_own[person.Lasting] is not { } own) return [.. now.Select(j => (j.Type, (string?)null))];
        if (!_wiped.Remove(person.Lasting) && !given)
        {
            own.RemoveAll(j => Medical(j.Type) && !now.Exists(n => n.Type == j.Type));
            own.InsertRange(0, now.Where(n => !own.Exists(j => j.Type == n.Type)).Select(n => new OwnJob(n.Type, n.Site, n.Saved, 0)));
        }
        return [.. own.Where(j => Medical(j.Type)).Select(j => (j.Type, (string?)null))];
    }

    void GiveBack(World world, Person person)
    {
        _given.Remove(person.Lasting);
        if (!_own.Remove(person.Lasting, out var jobs) || jobs is null) return;
        SetJobs(person.Cold, [.. jobs.Select(j => new PermaJob(j.Type, j.Site, j.Saved)
            { Character = j.Follows == 0 ? CharacterId.None : world.LastingIds.Find(new LastingId(j.Follows)) })]);
    }

    // First aid, splints, then carrying the wounded to a bed. Each runs only while someone needs it, so a medic does their normal work in between
    static readonly List<(TaskType Row, string? Site)> MedicJobs =
        [(TaskType.JobMedic, null), (TaskType.SplintJob, null), (TaskType.FindAndRescueIfTheresBeds, null), (TaskType.FindBedAndPutIn, null)];

    // Every storage of the player's as a hauling job, the ones for what the most important stations make first
    List<(TaskType Row, string? Site)> Stores(World world, List<Station> stations)
    {
        int faction = world.Player.Faction;
        return [.. world.Machines.All
            .Where(m => m.Data.IsStorageBuilding && m.Storage is not null && world.Buildings.Find(m.Site) is { Complete: true } site && site.Owner == faction)
            .OrderBy(m => stations.Where(s => s.Data.Output is { } made && m.Data.StorageLimit.Contains(made.Item)).Select(s => Rank(s.Data)).DefaultIfEmpty(int.MaxValue).Min())
            .ThenBy(m => m.Site, StringComparer.Ordinal)
            .Select(m => (TaskType.OperateStorage, (string?)m.Site))];
    }

    // The medic: the best at it, someone carrying a kit before someone a little better without. The hauler: whoever the skilled stations miss least
    void PickRoles(List<Person> people, List<Station> stations, List<(TaskType Row, string? Site)> stores)
    {
        if (!_roles || !people.Exists(p => p.Lasting == _medic)) _medic = 0;
        if (!_roles || people.Count < HaulerFrom || stores.Count == 0 || !people.Exists(p => p.Lasting == _hauler)) _hauler = 0;
        if (!_roles) return;
        if (_medic == 0)
            _medic = people.Where(p => p.Lasting != _hauler).OrderByDescending(p => p.Skill((int)StatsEnumerated.Medic) + (HasKit(p) ? 15 : 0)).ThenBy(p => p.Slot)
                .FirstOrDefault()?.Lasting ?? 0;
        if (_hauler != 0 || people.Count < HaulerFrom || stores.Count == 0) return;
        var skilled = stations.Where(s => !s.Dummy && s.Data.Stat > 0 && (s.Data.IsCrafting || s.Data.IsResearch || s.Data.Farm is not null)).Select(s => s.Data.Stat).Distinct().ToList();
        _hauler = people.Where(p => p.Lasting != _medic).OrderBy(p => skilled.Count == 0 ? 0 : skilled.Max(p.Skill)).ThenBy(p => p.Slot).First().Lasting;
    }

    const int KitFunction = 1;   // the game's item function of a first aid kit

    static bool HasKit(Person p) => p.Cold.Inventory is { } bag
        && bag.Items.Concat(bag.Backpack?.Contents?.Items ?? Enumerable.Empty<Meitou.Simulation.Items.ItemInstance>()).Any(i => i.ItemFunction == KitFunction && i.Quantity > 0);

    // The player's finished stations that take an operator (machines, benches, farms, research) and training dummies, in the saved order; new
    // ones are added at the end with a default rule, gone ones dropped
    List<Station> Stations(World world)
    {
        int faction = world.Player.Faction;
        var found = new Dictionary<string, (Machine Machine, string Name, Vector3 Position)>();
        foreach (var machine in world.Machines.All)
        {
            var data = machine.Data;
            if (!(data.IsTraining || data.Operable && !data.IsAutomatic)) continue;
            if (world.Buildings.Find(machine.Site) is not { Complete: true } site || site.Owner != faction) continue;
            found[machine.Site] = (machine, string.IsNullOrWhiteSpace(site.Name) ? data.Name : site.Name, site.Position);
        }

        _order.RemoveAll(c => !found.ContainsKey(c.Site));
        foreach (var (siteId, (machine, _, _)) in found.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (_order.Exists(c => c.Site == siteId)) continue;
            var data = machine.Data;
            int firstDummy = _order.FindIndex(c => found[c.Site].Machine.Data.IsTraining);
            _order.Insert(data.IsTraining || firstDummy < 0 ? _order.Count : firstDummy, new StationConfig
            {
                Site = siteId,
                Rule = data.IsTraining ? StationRule.Below : data.Farm is not null ? StationRule.Anyone : StationRule.Best,
                Threshold = data.IsTraining ? (int)data.OutputValue : 25,
                Workers = Math.Max(1, data.MaxOperators),
            });
        }

        return [.. _order.Select(c => new Station(c, found[c.Site].Machine, found[c.Site].Name, found[c.Site].Position))];
    }

    // The player's living people (no animals, prisoners or slaves), in slot order; the managed ones are returned, everyone in `all`
    List<Person> People(World world, out List<Person> all)
    {
        int faction = world.Player.Faction;
        var table = world.Characters;
        all = [];
        for (int slot = 0; slot < table.HighWater; slot++)
        {
            if (table.Cold(slot) is not { IsPlayer: true, DiedTick: < 0, IsImprisoned: false } cold || cold.Faction != faction) continue;
            if (SquadRegistry.IsAnimal(cold) || cold.SlaveState != 0) continue;
            var id = table.IdOf(slot);
            all.Add(new Person(slot, id, cold, world.LastingIds.GetOrGive(id).Value, table.Next[slot].Position));
        }
        return [.. all.Where(p => !_unmanaged.Contains(p.Lasting))];
    }

    // The recommended setup, redone every solve while the auto plan is on, from the stations there are and how many managed people there are.
    // Order: food (farms, cooking), raw resources (mines), refining, research, crafting, everything else, training dummies last. Crafting and
    // research take the best person with at least CraftMinSkill (quality and speed follow skill; nobody that good leaves it empty); the rest take "Anyone", which keeps the skilled people free for the
    // stations below that need them. Workers: every station gets one person in that order while people last, then the rest fill stations up
    // to their maximum in the same order. Dummies take whoever is left and still below their cap
    List<Station> Plan(List<Station> stations, List<Person> people)
    {
        var ordered = stations
            .OrderBy(s => Rank(s.Data))
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ThenBy(s => s.Config.Site, StringComparer.Ordinal)
            .ToList();
        _order.Clear();
        _order.AddRange(ordered.Select(s => s.Config));

        foreach (var s in ordered)
        {
            s.Config.Rule = s.Dummy ? StationRule.Below : s.Data.IsCrafting || s.Data.IsResearch ? StationRule.AtLeast : StationRule.Anyone;
            s.Config.Threshold = s.Dummy ? s.Cap : (int)CraftMinSkill;
            s.Config.Workers = s.Dummy ? s.Max : 0;
        }

        // Specialists first: each one keeps a place at a highest-skill station that uses their best skill, however low it is in the order
        int left = people.Count;
        var skilled = ordered.Where(s => !s.Dummy && s.Data.Stat > 0 && s.Config.Rule == StationRule.AtLeast).ToList();
        foreach (var p in people.OrderByDescending(p => skilled.Count == 0 ? 0 : skilled.Max(s => p.Skill(s.Data.Stat))).ThenBy(p => p.Slot))
        {
            float best = skilled.Count == 0 ? 0 : skilled.Max(s => p.Skill(s.Data.Stat));
            if (best < SpecialistSkill || left == 0) break;
            if (skilled.FirstOrDefault(s => p.Skill(s.Data.Stat) >= best && s.Config.Workers < s.Max) is not { } home) continue;
            home.Config.Workers++;
            left--;
        }

        // Then the places, in this order: one worker for each different station, category by category in your priority order (food first
        // by default, so food always wins); then one for each repeat of a station (the second cactus farm), again by category; then extra
        // workers. A highest-skill station nobody is any good at (below CraftMinSkill) gets nobody: bad gear isn't worth a good farmer's time
        var staffed = ordered.Where(s => !s.Dummy && !(s.Config.Rule == StationRule.AtLeast && s.Data.Stat > 0
                && people.All(p => p.Skill(s.Data.Stat) < CraftMinSkill))).ToList();
        foreach (var (station, worker) in Places(staffed))
        {
            if (left == 0) break;
            if (station.Config.Workers > worker) continue;   // a specialist already holds this place
            station.Config.Workers = worker + 1;
            left--;
        }
        return ordered;
    }

    // Every station's places in the order the auto plan hands them out (stations are already in category order): first workers of each
    // different station, then first workers of repeats, then second workers, third, and so on
    static IEnumerable<(Station Station, int Worker)> Places(List<Station> stations)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var firsts = new List<Station>();
        var repeats = new List<Station>();
        foreach (var s in stations) (seen.Add(s.Name) ? firsts : repeats).Add(s);
        foreach (var s in firsts) yield return (s, 0);
        foreach (var s in repeats) yield return (s, 0);
        int most = stations.Count == 0 ? 0 : stations.Max(s => s.Max);
        for (int worker = 1; worker < most; worker++)
            foreach (var s in stations)
                if (worker < s.Max) yield return (s, worker);
    }

    // What kind of station it is, for the priority categories
    Category Kind(MachineData d) =>
        d.IsTraining ? Category.Training
        : d.Farm is not null || d.Stat is (int)StatsEnumerated.Farming or (int)StatsEnumerated.Cooking ? (MakesFood(d) ? Category.Food : Category.Crops)
        : d.Function is MachineData.MineFunction or MachineData.NaturalMineFunction ? Category.Mining
        : d.IsResearch || d.Stat is (int)StatsEnumerated.Science or (int)StatsEnumerated.Engineering or (int)StatsEnumerated.Robotics
            ? Category.Technology
        : d.Stat is (int)StatsEnumerated.SmithingWeapon or (int)StatsEnumerated.SmithingArmour or (int)StatsEnumerated.SmithingBow
            ? Category.Military
        : d.Function is MachineData.RefineryFunction or MachineData.ItemFurnaceFunction ? Category.Refining
        : Category.Other;

    // Whether a farm or food station feeds people. Fibre farms (cotton, hemp) and drink stills don't; everything else in the food chain does
    // (cactus, wheat, the grain silo and stoves), even when its crop is an ingredient rather than a meal
    static readonly string[] NotFood = ["cotton", "hemp", "grog", "rum", "sake", "still", "brew"];
    static bool MakesFood(MachineData d) => !NotFood.Any(w => d.Name.Contains(w, StringComparison.OrdinalIgnoreCase));

    // Where a station sorts in the auto plan: by its category's place in the priority order, training dummies last
    int Rank(MachineData d) => Math.Max(0, _categories.IndexOf(Kind(d)));

    // Training ranks above some work (Battle ready): a dummy as someone's station then comes before their backups
    bool TrainingFirst => _categories.IndexOf(Category.Training) < _categories.Count - 1;

    // First, specialists: a person whose best station skill is high (SpecialistSkill or more) goes to a station that uses that skill and takes
    // the highest skill, before any station gets to pick, so a 90 weaponsmith isn't taken by the mine for their labouring. The strongest
    // specialists are placed first. Then the stations in priority order each take the best free people their rule allows
    static void Assign(List<Station> stations, List<Person> people)
    {
        var free = new List<Person>(people);
        var skilled = stations.Where(s => !s.Dummy && s.Data.Stat > 0 && s.Config.Rule is StationRule.Best or StationRule.AtLeast).ToList();
        var specialists = free
            .Select(p => (Person: p, Best: skilled.Count == 0 ? 0 : skilled.Max(s => p.Skill(s.Data.Stat))))
            .Where(x => x.Best >= SpecialistSkill)
            .OrderByDescending(x => x.Best).ThenBy(x => x.Person.Slot)
            .ToList();
        foreach (var (person, best) in specialists)
        {
            var station = skilled.FirstOrDefault(s => person.Skill(s.Data.Stat) >= best && Fits(s, person)
                && s.Assigned.Count < Math.Min(s.Config.Workers, s.Max));
            if (station is null) continue;
            station.Assigned.Add(person);
            free.Remove(person);
        }

        for (int i = 0; i < stations.Count; i++)
        {
            var station = stations[i];
            int want = Math.Min(station.Config.Workers, station.Max) - station.Assigned.Count;
            if (station.Config.Rule == StationRule.Off || want <= 0) continue;

            var later = stations.Skip(i + 1).Where(s => !s.Dummy && s.Data.Stat != station.Data.Stat && s.Data.Stat != (int)StatsEnumerated.Labouring
                && (s.Config.Rule is StationRule.Best or StationRule.AtLeast || s.Config.Rule == StationRule.Anyone && s.Config.Workers > 0)).ToList();
            var picked = Ranked(station, free, later).Take(want).ToList();
            station.Assigned.AddRange(picked);
            foreach (var p in picked) free.Remove(p);
        }
    }

    // Anyone: whoever is good at this without being needed more elsewhere. Everyone's labouring runs ahead of their other skills and matters less,
    // so it counts for a quarter. Otherwise a good farmer would go to the mine
    const float LabourWeight = 0.25f;

    static IEnumerable<Person> Ranked(Station station, IEnumerable<Person> candidates, List<Station> later)
    {
        int stat = station.Data.Stat;
        var ok = candidates.Where(p => Fits(station, p));
        return station.Config.Rule switch
        {
            StationRule.Anyone => ok.OrderByDescending(p => p.Skill(stat) * (stat == (int)StatsEnumerated.Labouring ? LabourWeight : 1)
                - (later.Count == 0 ? 0 : later.Max(s => p.Skill(s.Data.Stat)))).ThenBy(p => p.Slot),
            StationRule.Lowest => ok.OrderBy(p => p.Skill(stat)).ThenBy(p => p.Slot),
            _ => ok.OrderByDescending(p => p.Skill(stat)).ThenBy(p => p.Slot),
        };
    }

    static bool Fits(Station station, Person p)
    {
        float skill = p.Skill(station.Data.Stat);
        if (!p.Near(station)) return false;
        if (station.Dummy && skill >= station.Cap) return false;
        return station.Config.Rule switch
        {
            StationRule.Off => false,
            StationRule.AtLeast => skill >= station.Config.Threshold,
            StationRule.Below => skill < station.Config.Threshold,
            _ => true,
        };
    }

    // Keep topped up: a farm out of water or a machine with an empty input that nobody operates gets one managed person to fill it. It goes
    // first in their list; filling is all a growing farm asks, so once it's full the job can't run and they carry on with their own work.
    // Spread out: at most two per person, whoever their own station misses least first (filling takes no skill)
    void Supply(List<Station> stations, List<Person> people)
    {
        _fills.Clear();
        if (!_supply || people.Count == 0) return;
        var count = people.ToDictionary(p => p.Id, _ => 0);

        // Harvest first: a ripe crop is the one job that can't wait (it rots, and the farm sits idle until it's cleared). Each ripe or full farm
        // gets up to HarvestCrew people on it before anything else in their lists, the best farmers first (a low roll floats "Failed" and
        // gives nothing), leaving specialists at their benches. Its own operators count towards the crew
        foreach (var farm in stations.Where(s => s.Config.Rule != StationRule.Off && s.Machine.Farm is { Status: FarmStatus.Harvest or FarmStatus.OutputFull })
                     .OrderBy(s => Rank(s.Data)))
        {
            int crew = Math.Min(farm.Max, HarvestCrew) - farm.Assigned.Count;
            var helpers = people
                .Where(p => count[p.Id] == 0 && p.Near(farm) && !farm.Assigned.Contains(p)
                    && stations.Find(s => s.Assigned.Contains(p)) is not { Config.Rule: StationRule.AtLeast or StationRule.Best })
                .OrderByDescending(p => p.Skill(farm.Data.Stat)).ThenBy(p => p.Slot)
                .Take(Math.Max(0, crew));
            foreach (var helper in helpers)
            {
                count[helper.Id]++;
                if (!_fills.TryGetValue(helper.Id, out var list)) _fills[helper.Id] = list = [];
                list.Add(farm);
            }
        }

        var needy = stations.Where(s => !s.Dummy && s.Config.Rule != StationRule.Off && s.Assigned.Count == 0 && Needs(s)).ToList();
        foreach (var station in needy)
        {
            var filler = people
                .Where(p => count[p.Id] < 2 && p.Near(station))
                .OrderBy(p => count[p.Id])
                .ThenBy(p => stations.Find(s => s.Assigned.Contains(p)) is { Config.Rule: StationRule.AtLeast or StationRule.Best } ? 1 : 0)
                .ThenBy(p => stations.Find(s => s.Assigned.Contains(p)) is { } own ? p.Skill(own.Data.Stat) * (own.Data.Stat == (int)StatsEnumerated.Labouring ? LabourWeight : 1) : 0)
                .ThenBy(p => p.Slot)
                .FirstOrDefault();
            if (filler is null) continue;
            count[filler.Id]++;
            if (!_fills.TryGetValue(filler.Id, out var list)) _fills[filler.Id] = list = [];
            list.Add(station);
        }
    }

    // A farm or producing machine with an empty input (a farm's water, a refinery's ore); crafting benches are left to their crafter
    static bool Needs(Station s) => (s.Data.Farm is not null || s.Data.Inputs.Count > 0 && !s.Data.IsCrafting) && s.Machine.HasEmptyInputs;

    // A person's managed jobs: their station, backups with room, then dummies they can still learn from
    (List<(TaskType Row, string Site)> Work, List<(TaskType Row, string Site)> Train) Jobs(Person person, List<Station> stations)
    {
        var jobs = new List<(TaskType, string)>();
        _fills.TryGetValue(person.Id, out var fills);
        if (fills is not null) jobs.AddRange(fills.Select(f => (f.Row, f.Config.Site)));
        var primary = stations.Find(s => s.Assigned.Contains(person));
        // A dummy as their station comes after real work, unless training ranks above work in the priorities
        if (primary is not null && (!primary.Dummy || TrainingFirst)) jobs.Add((primary.Row, primary.Config.Site));

        // Backups, for when their own station has nothing to do (a growing crop): first the stations with room highest in the priority order
        // (food first by default, so a farmer goes on to the next farm to water or harvest), then the ones that use what they're best at
        // (a strong labourer to the mine before the dummy). Skill alone sent every farmer to the mines: everyone's labouring beats farming
        var open = stations
            .Select((s, index) => (Station: s, Index: index))
            .Where(x => x.Station != primary && fills?.Contains(x.Station) != true && !x.Station.Dummy && x.Station.Assigned.Count < x.Station.Max && Fits(x.Station, person))
            .ToList();
        var backups = open.OrderBy(x => Rank(x.Station.Data)).ThenBy(x => x.Station.Assigned.Count + _backupLoad.GetValueOrDefault(x.Station))
            .ThenByDescending(x => person.Skill(x.Station.Data.Stat)).ThenBy(x => x.Index)
            .Take(PriorityBackups).ToList();
        backups.AddRange(open.Except(backups).OrderByDescending(x => person.Skill(x.Station.Data.Stat)).ThenBy(x => x.Index).Take(SkillBackups));
        foreach (var (s, _) in backups.Take(PriorityBackups)) _backupLoad[s] = _backupLoad.GetValueOrDefault(s) + 1;
        foreach (var (s, _) in backups) jobs.Add((s.Row, s.Config.Site));

        var train = new List<(TaskType, string)>();
        if (_autoTrain)
        {
            foreach (var s in stations)
            {
                if (!s.Dummy || !person.Near(s) || s.Config.Rule == StationRule.Off || person.Skill(s.Data.Stat) >= s.Cap || jobs.Exists(j => j.Item2 == s.Config.Site)) continue;
                train.Add((s.Row, s.Config.Site));
            }
        }
        return (jobs, train);
    }

    // A managed character's job list is only what the work manager gives them: the medic's or hauler's jobs, their station, its
    // backups, then training. Their own jobs (building, guarding) wait in _own until it lets go of them. Nothing changes when the list already matches,
    // so the game isn't made to replan
    static void Write(CharacterCold cold, List<(TaskType Row, string? Site)> role, List<(TaskType Row, string Site)> work, List<(TaskType Row, string Site)> train)
    {
        var wanted = role.Select(j => j.Site is { } site ? new PermaJob(j.Row, site) : PermaJob.Untargeted(j.Row))
            .Concat(work.Select(w => new PermaJob(w.Row, w.Site)))
            .Concat(train.Select(t => new PermaJob(t.Row, t.Site)))
            .ToList();
        SetJobs(cold, wanted);
    }

    static void SetJobs(CharacterCold cold, List<PermaJob> wanted)
    {
        if (wanted.Select(j => (j.Type, j.Site, j.Character)).SequenceEqual(cold.Jobs.Select(j => (j.Type, j.Site, j.Character)))) return;

        var orders = cold.Orders;
        cold.Jobs.Clear();
        foreach (var job in wanted)
        {
            // Restore keeps the job's own fields and adds no companion; a job it refuses (none should be) is put back as it was
            if (!PermaJobs.Restore(cold, job.Type, job) && !cold.Jobs.Contains(job)) cold.Jobs.Add(job);
        }
        cold.Orders = orders;   // adding a job switches Jobs on, and that's the player's switch
    }

    // "Inventory full" over a player character who stops working a farm because its store is full and goes to carry the crop off, like
    // the game's own "Failed". Display only (a floater), so it changes nothing in the simulation
    readonly Dictionary<int, string> _farming = [];

    static void HaulNotices(World world, Dictionary<int, string> farming)
    {
        var table = world.Characters;
        for (int slot = 0; slot < table.HighWater; slot++)
        {
            var cold = table.Cold(slot);
            string? now = cold is { IsPlayer: true, Operating: true, OperateSite: { } site } && world.Machines.Find(site) is { Farm: not null } ? site : null;
            if (farming.TryGetValue(slot, out var was) && was != now)
            {
                farming.Remove(slot);
                if (cold is { IsPlayer: true } && world.Machines.Find(was) is { Farm.Status: FarmStatus.OutputFull })
                    world.Floaters?.Enqueue(Floater.HarvestFailed(table.IdOf(slot), table.Next[slot].Position, "Inventory full"));
            }
            if (now is not null) farming[slot] = now;
        }
    }

    // While a player character trains at a Melee Attack dummy with a weapon out, that weapon's skill also rises, up to the dummy's cap
    static void WeaponXp(World world)
    {
        var table = world.Characters;
        for (int slot = 0; slot < table.HighWater; slot++)
        {
            if (table.Cold(slot) is not { IsPlayer: true, Operating: true, OperateSite: { } siteId, Stats: { } stats } cold) continue;
            if (world.Machines.Find(siteId) is not { Data: { IsTraining: true } data }) continue;
            if (data.Stat != (int)StatsEnumerated.MeleeAttack || cold.Fighter?.Weapon is not { } weapon) continue;

            var skill = weapon.Skill;
            float amount = world.FrameSeconds(world.TickSeconds) * ProductionSystem.TrainingRate * WeaponXpShare;
            if (amount > 0) stats.Gain(skill, amount, data.OutputValue);
        }
    }

    void Publish(List<Station> stations, List<Person> everyone, List<Person> managed, List<Person> near)
    {
        var views = stations.Select(s => new StationView(s.Config.Site, s.Name, SkillName(s.Data.Stat), s.Dummy, s.Cap, s.Max, s.Config.Rule,
            s.Config.Threshold, s.Config.Workers,
            [.. s.Assigned.Select(p => (p.Cold.Name, (int)p.Skill(s.Data.Stat)))])).ToList();

        var people = everyone.Select(p =>
        {
            bool isManaged = managed.Contains(p);
            string doing = !isManaged || !_enabled ? "Not managed"
                : !near.Contains(p) ? "Away from base"
                : p.Down ? "Knocked out"
                : p.Off ? "Jobs switched off"
                : stations.Find(s => s.Assigned.Contains(p)) is { } at ? at.Name
                : _autoTrain && stations.Exists(s => s.Dummy && s.Config.Rule != StationRule.Off && p.Skill(s.Data.Stat) < s.Cap) ? "Training"
                : "Free";
            if (isManaged && _enabled && p.Lasting == _hauler) doing = "Hauler";
            if (isManaged && _enabled && p.Lasting == _medic) doing = HasKit(p) ? "Medic, " + doing : "Medic (needs a kit), " + doing;
            return new PersonView(p.Lasting, p.Id, p.Cold.Name, isManaged, doing);
        }).ToList();

        Published = new WorkView(_enabled, _autoTrain, _weaponXp, _autoPlan, _supply, views, people) { Categories = [.. _categories], Roles = _roles };

        if (debugPath is not null) Dump(stations, everyone, managed);
    }

    // The debug dump: every solve rewrites debug.txt in the mod's folder with each station's rule and workers, and each person's work skills,
    // where they are assigned, what they are doing right now and their job list. Read by hand (or by Claude) to check the assignments
    void Dump(List<Station> stations, List<Person> everyone, List<Person> managed)
    {
        try
        {
            var names = stations.ToDictionary(s => s.Config.Site, s => s.Name);
            string Site(string? id) => id is null ? "-" : names.TryGetValue(id, out var n) ? n : id;
            var lines = new List<string>
            {
                $"work manager debug, written {DateTime.Now:HH:mm:ss}",
                $"managing {_enabled}, auto plan {_autoPlan}, keep topped up {_supply}, auto-train {_autoTrain}, weapon XP {_weaponXp}, medic and hauler {_roles}; {stations.Count} stations, "
                    + $"{managed.Count} managed of {everyone.Count} people",
                "",
                "STATIONS (priority order): rule, workers wanted/max, assigned",
            };
            for (int i = 0; i < stations.Count; i++)
            {
                var s = stations[i];
                lines.Add($"{i + 1,3}. {s.Name} [{SkillName(s.Data.Stat)}, {Kind(s.Data).ToString().ToLowerInvariant()}{(s.Dummy ? $", cap {s.Cap}" : "")}] "
                    + $"{Rules.Label(s.Config.Rule, s.Config.Threshold)} {Math.Min(s.Config.Workers, s.Max)}/{s.Max}: "
                    + string.Join(", ", s.Assigned.Select(p => $"{p.Cold.Name} {(int)p.Skill(s.Data.Stat)}"))
                    + (s.Machine.HasEmptyInputs ? "  [EMPTY INPUT]" : ""));
            }
            lines.Add("");
            lines.Add("PEOPLE: skills (" + string.Join(" ", WorkSkills.Select(Short)) + ")");
            foreach (var p in everyone)
            {
                var at = stations.Find(s => s.Assigned.Contains(p));
                string skills = string.Join(" ", WorkSkills.Select(k => $"{Short(k)}{(int)p.Skill((int)k)}"));
                lines.Add($"- {p.Cold.Name}{(managed.Contains(p) ? "" : " (not managed)")}{(p.Lasting == _medic ? " (medic)" : p.Lasting == _hauler ? " (hauler)" : "")}");
                lines.Add($"    skills: {skills}");
                if (_fills.TryGetValue(p.Id, out var fill)) lines.Add($"    filling or harvesting first: {string.Join(", ", fill.Select(f => f.Name))}");
                lines.Add($"    assigned: {at?.Name ?? "nothing"}; now: {p.Cold.Running?.Row} {(p.Cold.Operating ? "operating " + Site(p.Cold.OperateSite) : "not operating")}");
                lines.Add($"    jobs: {string.Join(" > ", p.Cold.Jobs.Select(j => $"{j.Type}@{Site(j.Site)}"))}");
            }
            File.WriteAllLines(debugPath!, lines);
        }
        catch (IOException)
        {
            // the file is open elsewhere; the next solve tries again
        }
    }

    static string Short(StatsEnumerated stat) => stat switch
    {
        StatsEnumerated.Labouring => "Lab",
        StatsEnumerated.Farming => "Farm",
        StatsEnumerated.Cooking => "Cook",
        StatsEnumerated.Science => "Sci",
        StatsEnumerated.Engineering => "Eng",
        StatsEnumerated.Robotics => "Rob",
        StatsEnumerated.SmithingWeapon => "Wpn",
        StatsEnumerated.SmithingArmour => "Arm",
        StatsEnumerated.SmithingBow => "Bow",
        StatsEnumerated.Medic => "Med",
        _ => stat.ToString(),
    };

    static string SkillName(int stat) => stat <= 0 ? "No skill" : Spaced(((StatsEnumerated)stat).ToString());

    static string Spaced(string name) =>
        string.Concat(name.Select((ch, i) => i > 0 && char.IsUpper(ch) ? " " + char.ToLowerInvariant(ch) : ch.ToString()));

    public void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(7);
        w.Write(_enabled);
        w.Write(_autoTrain);
        w.Write(_weaponXp);
        w.Write(_autoPlan);
        w.Write(_supply);
        w.Write(Categories.Pack(_categories));
        w.Write(_roles);
        w.Write(_medic);
        w.Write(_hauler);
        w.Write(_order.Count);
        foreach (var c in _order)
        {
            w.Write(c.Site);
            w.Write((int)c.Rule);
            w.Write(c.Threshold);
            w.Write(c.Workers);
        }
        w.Write(_unmanaged.Count);
        foreach (ulong id in _unmanaged.Order()) w.Write(id);
        w.Write(_own.Count);
        foreach (var (id, jobs) in _own.OrderBy(pair => pair.Key))
        {
            w.Write(id);
            w.Write(jobs?.Count ?? -1);
            foreach (var j in jobs ?? [])
            {
                w.Write((int)j.Type);
                w.Write(j.Site ?? "");
                w.Write(j.Saved.Type);
                w.Write(j.Saved.C);
                w.Write(j.Saved.Cs);
                w.Write(j.Saved.I);
                w.Write(j.Saved.S);
                w.Write(j.Follows);
            }
        }
        w.Write(_given.Count);
        foreach (ulong id in _given.Order()) w.Write(id);
    }

    public void Read(Stream stream)
    {
        using var r = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        int version = r.ReadInt32();
        if (version is not (1 or 2 or 3 or 4 or 5 or 6 or 7)) return;
        _enabled = r.ReadBoolean();
        _autoTrain = r.ReadBoolean();
        _weaponXp = r.ReadBoolean();
        _autoPlan = version < 2 || r.ReadBoolean();   // saves from before the auto plan start with it on
        _supply = version < 3 || r.ReadBoolean();
        _categories.Clear();
        _categories.AddRange(version >= 4 && Categories.Unpack(r.ReadInt32()) is { } saved ? saved : Categories.Default);
        _roles = version < 5 || r.ReadBoolean();
        (_medic, _hauler) = version < 5 ? (0, 0) : (r.ReadUInt64(), r.ReadUInt64());
        _order.Clear();
        int count = r.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            string site = r.ReadString();
            var rule = (StationRule)r.ReadInt32();
            _order.Add(new StationConfig
            {
                Site = site,
                Rule = Enum.IsDefined(rule) ? rule : StationRule.Best,
                Threshold = Math.Clamp(r.ReadInt32(), 0, 100),
                Workers = Math.Clamp(r.ReadInt32(), 0, 64),
            });
        }
        _unmanaged.Clear();
        int unmanaged = r.ReadInt32();
        for (int i = 0; i < unmanaged; i++) _unmanaged.Add(r.ReadUInt64());
        _own.Clear();
        _oldSave = version < 6;
        _given.Clear();
        int owners = version < 6 ? 0 : r.ReadInt32();
        for (int i = 0; i < owners; i++)
        {
            ulong id = r.ReadUInt64();
            int jobs = r.ReadInt32();
            if (jobs < 0)
            {
                _own[id] = null;
                continue;
            }
            var list = _own[id] = [];
            for (int j = 0; j < jobs; j++)
            {
                var type = (TaskType)r.ReadInt32();
                string site = r.ReadString();
                list.Add(new OwnJob(type, site.Length == 0 ? null : site,
                    new Hand(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32()), r.ReadUInt64()));
            }
        }
        int given = version < 7 ? 0 : r.ReadInt32();
        for (int i = 0; i < given; i++) _given.Add(r.ReadUInt64());
        _wiped.Clear();
        if (version >= 7) return;
        _wiped.UnionWith(_own.Keys);
        if (_medic != 0) _given.Add(_medic);
    }
}
