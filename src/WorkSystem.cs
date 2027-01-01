using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Gameplay.Construction;
using Meitou.Data.Save;
using Meitou.Data.Fcs;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Data.World;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Production;

namespace WorkManager;

// One simulation side for each clan
sealed class WorkClans(Func<WorkSystem> make) : PerClan<WorkView>(make), IModSaveData, IPausedCommandHandler
{
    protected override object Send(List<(int Clan, WorkView View)> all) => Coop<WorkView>.Send(all);
}

// The dispatcher. Every 10 seconds of game time, and right after any edit (paused too), it ranks the player's stations, gives each one the best
// free people its rule allows, and replaces each managed character's job list with the result: their station first, then up to three
// backup stations that still have room, then the training dummies they can still learn from. The game's own job system does the work: the
// first job on the list that can run wins, so a blocked station passes them on to the next. While the auto plan is on (the default) it also
// picks the station order, rules and worker counts itself; moving a station or changing its rule turns the auto plan off
sealed class WorkSystem(PopulationSystem? population, string? debugPath) : IModSaveData, IClanBrain<WorkView>
{
    const int SolveEveryTicks = 300;
    const int PriorityBackups = 4, SkillBackups = 3, HarvestCrew = 3;
    const int HaulerFrom = 6;           // managed people before one of them only hauls
    const int PeoplePerBuilder = 8, MostBuilders = 4;   // the auto pick: one builder, and one more for every 8 people
    const int BuildLinger = 900;        // ticks the builders stay off their stations after the last work, so a site short on materials doesn't shuffle everyone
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
    bool _build = true;
    readonly HashSet<ulong> _pickedBuilders = [];   // the player's own pick; empty: the work manager picks
    readonly List<ulong> _builders = [];            // who has the job now, by lasting id
    long _buildUntil;                               // while there's something to build, the builders have no station
    readonly Dictionary<CharacterId, List<Station>> _fills = [];
    readonly Dictionary<string, ulong> _tending = [];   // who looks after each machine that works by itself, by site
    readonly List<Category> _categories = [.. Categories.Default];
    readonly Dictionary<Station, int> _backupLoad = [];   // how many people have each station as a backup this solve, to spread them
    readonly Dictionary<ulong, string> _at = [];          // the station each person had after the last solve, by lasting id, so they stay there (see Settle)
    readonly Dictionary<string, ulong> _filling = [];     // who keeps each empty station topped up, by site, so that doesn't hop around either
    readonly Dictionary<ulong, Station> _spare = [];      // the place each person has this solve for when their own station has nothing to do
    long _nextSolve;

    // The job list each managed person had before the work manager took over, by lasting id, given back when it lets go of them (Managed off, the
    // whole manager off, or away from the base). Null: taken over by a version that didn't keep it, so their list stays as it is
    readonly Dictionary<ulong, List<OwnJob>?> _own = [];
    bool _oldRoles;     // the save is from when a role went on to the next person while the last one kept its jobs, so those are cleaned up
    bool _haulAgain;    // Medic, hauler was just switched on: the storages the player deleted from someone's list count again
    readonly HashSet<string> _unready = [];     // stations being upgraded or in ruins. They keep their settings, but the list doesn't show them
    bool _oldSave;      // the save is from before own jobs were kept
    readonly HashSet<ulong> _wiped = [];    // from a save where medic jobs the player gave someone weren't kept: the ones in _own are missing from their list
    readonly HashSet<ulong> _given = [];    // whose medic jobs came from the medic role, by lasting id, to tell them from the player's own
    readonly HashSet<ulong> _wipedRoles = [];               // from a save where roles like Robotics were wiped: the ones in _own are missing from their list
    readonly Dictionary<ulong, List<OwnJob>> _wrote = [];   // each person's list after the last solve, to notice what the player adds and deletes
    readonly Dictionary<ulong, List<OwnJob>> _added = [];   // the jobs the player added since. They stay, and come first
    readonly HashSet<(ulong Person, string Site)> _refused = [];   // the station and storage jobs the player deleted: that person doesn't get them again
    readonly HashSet<TaskType> _dropped = [];               // the medic and hauler jobs the player deleted: nobody gets them until Medic, hauler is switched on again

    // Follows: the lasting id of the character a bodyguard job is on, 0 for none
    readonly record struct OwnJob(TaskType Type, string? Site, Hand Saved, ulong Follows)
    {
        public PermaJob? Was { get; init; }     // the job itself, with what the player set on it, like where to haul to. Not saved
    }

    // How far from a station someone can be and still work there. The game itself leaves a job alone from about 6,500
    const float WorkRange = 6000;

    // A station found this solve
    sealed record Station(StationConfig Config, Machine Machine, string Name, Vector3 Position)
    {
        public MachineData Data => Machine.Data;
        public bool Dummy => Data.IsTraining;
        public bool Auto => RunsItself(Data);
        public int Cap => Dummy ? (int)Data.OutputValue : 100;
        public int Max => Math.Max(1, Data.MaxOperators);
        public TaskType Row => Dummy ? TaskType.UseTrainingDummy : TaskType.OperateMachinery;
        public readonly List<Person> Assigned = [];
        public string? Given { get; init; }     // the player's own name for it. Only shown: the auto plan goes by the kind of station
        public string Shown => Given ?? Name;
    }

    sealed record Person(int Slot, CharacterId Id, CharacterCold Cold, ulong Lasting, Vector3 Position)
    {
        public bool Down => Cold.Medical is { Incapacitated: true };
        // Jobs switched off, with a left or a right click: the player wants them for something else, so they get no work until it's on again
        public bool Off => (Cold.Orders & CharacterOrders.Jobs) == 0;
        public bool Near(Station s) => Vector3.DistanceSquared(Position, s.Position) < WorkRange * WorkRange;
        // The stations whose job the player deleted from their list
        public required IReadOnlySet<(ulong, string)> Refused { get; init; }
        public bool Takes(Station s) => Near(s) && !Refused.Contains((Lasting, s.Config.Site));
        // Working there, or on the way
        public bool IsAt(Station s) => Cold.OperateSite == s.Config.Site;
        public float Skill(int stat) => stat > 0 && Cold.Stats is { } s ? s.Stored((StatsEnumerated)stat) : 0;
    }

    public WorkView Shown => Published;

    object IClanBrain<WorkView>.Blank => WorkView.Empty;

    object IClanBrain<WorkView>.Screen
    {
        get => Shown;
        set => Put((WorkView)value);
    }

    // On a player's side of a shared game
    internal static void Receive(WorldSnapshot snapshot) => Coop<WorkView>.Receive(snapshot, Put);

    static void Put(WorkView got) => Published = got;

    public void Ready(World world, bool fromSave)
    {
        _buildUntil = Math.Min(_buildUntil, world.Tick + BuildLinger);      // the game counts from 0 again after a load
        Solve(world);
    }

    public void SlowWorld(World world)
    {
        if (!_enabled)
        {
            // Someone who was a prisoner or away when this was switched off gets their own jobs back later
            if (_own.Count > 0 && world.Tick >= _nextSolve) Solve(world);
            return;
        }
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
                var shown = _order.Where(c => !_unready.Contains(c.Site)).ToList();
                int place = shown.Count == 0 ? from : _order.IndexOf(shown[Math.Clamp(edit.A, 0, shown.Count - 1)]);
                _order.RemoveAt(from);
                _order.Insert(place, moved);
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
                _refused.RemoveWhere(x => x.Person == edit.Person);   // off and on again starts fresh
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
                bool roles = (edit.A & 32) != 0;
                if (roles && !_roles)
                {
                    _dropped.Clear();
                    _haulAgain = true;
                }
                _roles = roles;
                break;
            case EditKind.SetBuilders:
                _build = edit.A != 0;
                _pickedBuilders.Clear();
                break;
            case EditKind.SetBuilder:
                // The pick starts from who builds now, so one click adds or removes just that person
                if (!_build) _builders.Clear();
                if (_pickedBuilders.Count == 0) _pickedBuilders.UnionWith(_builders);
                if (edit.A != 0) _pickedBuilders.Add(edit.Person);
                else _pickedBuilders.Remove(edit.Person);
                _build = _pickedBuilders.Count > 0;
                break;
        }
    }

    void Solve(World world)
    {
        _nextSolve = world.Tick + SolveEveryTicks;
        var managed = People(world, out var everyone);
        var all = Stations(world);
        // Where a townsperson of the Fiefdom mod works, Fiefdom decides
        var theirs = Town.Posts(world);
        var stations = theirs.Count == 0 ? all : [.. all.Where(s => !theirs.Contains(s.Config.Site))];
        if (stations.Count < all.Count) Last(theirs);
        // Whoever is far from every station (a squad out travelling, or no base yet) keeps their own jobs. Someone knocked out keeps their list,
        // but others take their station and their role until they're up
        var near = managed.Where(p => all.Exists(p.Near)).ToList();
        var people = near.Where(p => !p.Down && !p.Off).ToList();
        var stores = _roles ? Stores(world, stations) : [];
        if (_haulAgain) _refused.RemoveWhere(x => stores.Exists(j => j.Site == x.Site));
        _haulAgain = false;
        // Someone with Jobs switched off keeps their role, and nobody else gets it. Passing it on would hand it to the whole squad, one by one,
        // while the player is trying to stop it
        var staying = near.Where(p => !p.Down).ToList();
        foreach (var person in near) Changed(world, person);
        if (_hauler != 0 && stores.Count > 0 && stores.All(j => _refused.Contains((_hauler, j.Site!)))) _dropped.Add(TaskType.OperateStorage);
        PickRoles(people, staying, stations, stores);
        _pickedBuilders.RemoveWhere(id => Left(world, id));     // when the last one is gone it picks by itself again
        PickBuilders(people, staying, stations);
        if (people.Exists(p => _builders.Contains(p.Lasting) && HasBuildWork(world, p))) _buildUntil = world.Tick + BuildLinger;
        bool building = Building(world);
        // While there's something to build the builders do only that, and others take their stations. Nobody else stops working
        var workers = people.Where(p => p.Lasting != _hauler && !(building && _builders.Contains(p.Lasting))).ToList();
        // Someone the player gave a station works there, and someone the player has guarding gets no station
        foreach (var person in workers.ToList())
        {
            var added = _added.GetValueOrDefault(person.Lasting) ?? [];
            var at = stations.Find(s => added.Exists(j => j.Type == s.Row && j.Site == s.Config.Site));
            at?.Assigned.Add(person);
            if (at is not null || added.Exists(j => j.Follows != 0)) workers.Remove(person);
        }
        if (_autoPlan) stations = Plan(stations, workers);

        if (_oldSave)
        {
            _oldSave = false;
            if (_enabled) foreach (var person in managed) _own[person.Lasting] = null;
        }
        foreach (var person in everyone)
            if (!_enabled || !near.Contains(person)) GiveBack(world, person);
        Lost(world, everyone);

        if (_enabled)
        {
            Assign([.. stations.Where(s => !s.Auto)], workers);
            Settle([.. stations.Where(s => !s.Auto)], workers);
            Supply(stations, workers); _backupLoad.Clear();
            Tend(stations, workers, people.Find(p => p.Lasting == _hauler));
            Spares(people, stations);
            foreach (var person in people)
            {
                var (work, train) = Jobs(person, stations);
                TakeOver(world, person);
                var medical = OwnMedical(person);
                if (person.Lasting == _medic) _given.Add(person.Lasting);
                else _given.Remove(person.Lasting);
                List<(TaskType Row, string? Site)> role = [.. person.Lasting == _medic ? MedicJobs.Where(m => !_dropped.Contains(m.Row)) : [],
                    .. _builders.Contains(person.Lasting) ? BuildJobs : []];
                role = [.. person.Lasting == _medic ? [] : medical, .. OwnRoles(person), .. role,
                    .. person.Lasting == _hauler ? Tending(person, stations).Concat(stores.Where(j => !_refused.Contains((person.Lasting, j.Site!)))) : []];
                Write(world, person, Added(world, person), role, work, train);
                _wrote[person.Lasting] = Listed(world, person);
            }
            foreach (var person in near.Where(p => p.Off && !p.Down)) TakeRoles(world, person);
            if (people.Find(p => p.Lasting == _medic) is { } medic) PutInBed(world, medic);
            _oldRoles = false;
        }

        Publish(world, stations, everyone, managed, near, building);
    }

    static List<OwnJob> Listed(World world, Person person) => [.. person.Cold.Jobs.Select(j =>
        new OwnJob(j.Type, j.Site, j.Saved, j.Character.IsNone ? 0 : world.LastingIds.GetOrGive(j.Character).Value) { Was = j })];

    static bool Same(OwnJob a, OwnJob b) => a.Type == b.Type && a.Site == b.Site && a.Follows == b.Follows;

    // What the player did to the list since the last solve. A job they added stays, and one they deleted stays gone, instead of coming back or
    // going to the next person. An empty list says nothing: the game or another mod cleared it
    void Changed(World world, Person person)
    {
        ulong id = person.Lasting;
        if (person.Cold.Jobs.Count == 0 || !_wrote.TryGetValue(id, out var wrote)) return;
        var now = Listed(world, person);
        var gone = wrote.Where(w => !now.Exists(n => Same(n, w))).ToList();
        var come = now.Where(n => !wrote.Exists(w => Same(n, w))).ToList();
        if (gone.Count == 0 && come.Count == 0) return;
        _wrote[id] = now;
        _own.TryGetValue(id, out var own);

        foreach (var job in gone)
        {
            if (_added.TryGetValue(id, out var added)) added.RemoveAll(j => Same(j, job));
            if (job.Type == TaskType.JobBuilder && _builders.Contains(id)) Apply(new WorkEdit(EditKind.SetBuilder, "", 0, 0, 0, id) { Tick = 0 });
            if (Medical(job.Type) && _given.Contains(id))
            {
                _dropped.Add(job.Type);
                // Finding the wounded and carrying them to a bed are one job to the player
                if (job.Type is TaskType.FindAndRescueIfTheresBeds or TaskType.FindBedAndPutIn)
                    _dropped.UnionWith([TaskType.FindAndRescueIfTheresBeds, TaskType.FindBedAndPutIn]);
                own?.RemoveAll(j => _dropped.Contains(j.Type));
            }
            if (job.Site is { } site && StationWork(job.Type)) _refused.Add((id, site));
            if (!Medical(job.Type) && !OwnRole(job.Type)) own?.RemoveAll(j => Same(j, job));
        }
        foreach (var job in come)
        {
            if (Medical(job.Type))
            {
                if (_given.Contains(id)) _dropped.Remove(job.Type);
                continue;   // see OwnMedical
            }
            if (OwnRole(job.Type)) continue;   // see OwnRoles
            if (job.Type == TaskType.JobBuilder)
            {
                if (!_builders.Contains(id)) Apply(new WorkEdit(EditKind.SetBuilder, "", 1, 0, 0, id) { Tick = 0 });
                continue;
            }
            if (job.Site is { } site) _refused.Remove((id, site));
            if (!_added.TryGetValue(id, out var added)) _added[id] = added = [];
            added.Add(job);
            if (own is not null && !own.Exists(j => Same(j, job))) own.Add(job);
        }
    }

    static bool StationWork(TaskType type) =>
        type is TaskType.OperateMachinery or TaskType.OperateStorage or TaskType.OperateAutomaticMachinery or TaskType.UseTrainingDummy;

    static bool Medical(TaskType type) => MedicJobs.Exists(m => m.Row == type);

    // Roles the work manager doesn't hand out itself. They only run while there's something to do, so whoever has one keeps it and still works
    static bool OwnRole(TaskType type) => type is TaskType.JobRepairRobot or TaskType.LootAnimalsJob or TaskType.AttackEnemies
        or TaskType.FindADeadGuy or TaskType.DeadGuysGoInThePot or TaskType.PickupIntruders or TaskType.TakeIntruderOutside
        or TaskType.PickupIntrudersTown or TaskType.TakeIntruderOutsideTown;

    // The roles the player gave this person, before or after the work manager took over (see OwnMedical)
    List<(TaskType Row, string? Site)> OwnRoles(Person person)
    {
        var now = person.Cold.Jobs.Where(j => OwnRole(j.Type)).ToList();
        if (_own[person.Lasting] is not { } own) return [.. now.Select(j => (j.Type, j.Site))];
        if (!_wipedRoles.Remove(person.Lasting)) own.RemoveAll(j => OwnRole(j.Type) && !now.Exists(n => n.Type == j.Type && n.Site == j.Site));
        own.AddRange(now.Where(n => !own.Exists(j => j.Type == n.Type && j.Site == n.Site)).Select(n => new OwnJob(n.Type, n.Site, n.Saved, 0)));
        return [.. own.Where(j => OwnRole(j.Type)).Select(j => (j.Type, j.Site))];
    }

    // The jobs the player added that can still be done: the building is there, or whoever they follow is alive
    List<PermaJob> Added(World world, Person person)
    {
        if (!_added.TryGetValue(person.Lasting, out var added)) return [];
        added.RemoveAll(j => j.Site is { } site && Gone(world, site));
        if (added.Count == 0) _added.Remove(person.Lasting);
        return [.. added.Select(j => Given(world, j))];
    }

    // Rocks, and the machines and dummies in a town, aren't buildings of the save
    static bool Gone(World world, string site) => world.Buildings.Find(site) is null && world.Machines.Find(site) is null && world.Fixtures.Find(site) is null
        && !ProductionSystem.IsNatural(site) && !ProductionSystem.IsTownWork(site);

    static PermaJob Given(World world, OwnJob j) => j is { Was: { } was, Follows: 0 } ? was : new(j.Type, j.Site, j.Saved)
        { Character = j.Follows == 0 ? CharacterId.None : world.LastingIds.Find(new LastingId(j.Follows)) };

    // Someone with Jobs switched off keeps their list, but not the jobs of a role they no longer have
    void TakeRoles(World world, Person person)
    {
        if (!_own.TryGetValue(person.Lasting, out var own) || own is null) return;
        bool medic = person.Lasting != _medic && _given.Contains(person.Lasting),
            builder = !_builders.Contains(person.Lasting) && (_oldRoles || _wrote.TryGetValue(person.Lasting, out var wrote) && wrote.Exists(j => j.Type == TaskType.JobBuilder));
        var left = person.Cold.Jobs.Where(j => own.Exists(o => o.Type == j.Type)
            || !(medic && MedicJobs.Exists(m => m.Row == j.Type) || builder && j.Type == TaskType.JobBuilder)).ToList();
        if (left.Count == person.Cold.Jobs.Count) return;
        SetJobs(world, person.Slot, person.Cold, left);
        if (medic) _given.Remove(person.Lasting);
        if (_wrote.TryGetValue(person.Lasting, out var last)) last.RemoveAll(j => !left.Exists(l => l.Type == j.Type && l.Site == j.Site));
    }

    // The game's own Engineer job: it builds or repairs whatever is closest, fetches the materials, and can't run while there's nothing to do,
    // so a builder then carries on with the rest of their list
    static readonly List<(TaskType Row, string? Site)> BuildJobs = [(TaskType.JobBuilder, null)];

    bool Building(World world) => _builders.Count > 0 && world.Tick < _buildUntil;

    // Whether the Engineer job has something for this person. A site waiting for materials nobody has doesn't count
    static bool HasBuildWork(World world, Person p) =>
        world.SystemOf<ConstructionSystem>()?.EngineerWork(world, p.Slot) is { } work && Vector3.DistanceSquared(p.Position, work.Position) < WorkRange * WorkRange;

    // The builders: the player's pick, else the best engineers the skilled stations can spare. They keep the job, so it doesn't hop around
    void PickBuilders(List<Person> people, List<Person> staying, List<Station> stations)
    {
        if (!_build || _pickedBuilders.Count > 0)
        {
            _builders.Clear();
            if (_build) _builders.AddRange(staying.Where(p => _pickedBuilders.Contains(p.Lasting)).Select(p => p.Lasting));
            return;
        }
        int want = staying.Count == 0 ? 0 : Math.Min(1 + staying.Count / PeoplePerBuilder, MostBuilders);
        _builders.RemoveAll(id => id == _medic && people.Count > 1 || id == _hauler || !staying.Exists(p => p.Lasting == id));
        if (_builders.Count > want) _builders.RemoveRange(want, _builders.Count - want);
        if (_builders.Count == want) return;
        var skills = stations.Where(s => !s.Dummy && !s.Auto && s.Data.Stat > 0 && s.Data.Stat != (int)StatsEnumerated.Labouring && s.Data.Stat != (int)StatsEnumerated.Engineering)
            .Select(s => s.Data.Stat).Distinct().ToList();
        _builders.AddRange(people
            .Where(p => !_builders.Contains(p.Lasting) && p.Lasting != _hauler && (p.Lasting != _medic || people.Count == 1))
            .OrderByDescending(p => p.Skill((int)StatsEnumerated.Engineering) - (skills.Count == 0 ? 0 : skills.Max(p.Skill) / 2)).ThenBy(p => p.Slot)
            .Take(want - _builders.Count).Select(p => p.Lasting).ToList());
    }

    void TakeOver(World world, Person person)
    {
        if (_own.ContainsKey(person.Lasting)) return;
        var own = _own[person.Lasting] = Listed(world, person);
        if (_added.TryGetValue(person.Lasting, out var added)) added.RemoveAll(j => !own.Exists(o => Same(o, j)));   // deleted while they were away
    }

    // The medic jobs the player gave this person, before or after the work manager took over. They always stay, first in the list. What they add
    // or remove goes into _own too, so it's right when they get their own list back
    List<(TaskType Row, string? Site)> OwnMedical(Person person)
    {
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
        _wrote.Remove(person.Lasting);
        if (!_own.Remove(person.Lasting, out var jobs) || jobs is null) return;
        SetJobs(world, person.Slot, person.Cold, [.. jobs.Select(j => Given(world, j))]);
    }

    // Whether someone is dead or went their own way. Who can't be found may only be offline on a server
    static bool Left(World world, ulong id) => world.Characters.TryResolveNext(world.LastingIds.Find(new LastingId(id)), out int slot) && world.Characters.Cold(slot) is { } cold
        ? cold.DiedTick >= 0 || !cold.IsPlayer || !Clan.Mine(cold) : !Coop.Server(world);

    // People with jobs of the work manager who aren't in the list of everyone: dead, in a cage, or off to start a clan of their own
    void Lost(World world, List<Person> everyone)
    {
        foreach (ulong id in _own.Keys.Where(id => !everyone.Exists(p => p.Lasting == id)).ToList())
        {
            bool here = world.Characters.TryResolveNext(world.LastingIds.Find(new LastingId(id)), out int slot);
            if (!here && Coop.Server(world)) continue;
            var cold = here ? world.Characters.Cold(slot) : null;
            if (cold is not { IsPlayer: true, DiedTick: < 0 })
            {
                _own.Remove(id);
                continue;
            }
            if (cold.SlaveState != 0) continue;     // they get their jobs back when they're free
            if (!_enabled || !Clan.Mine(cold)) GiveBack(world, new Person(slot, world.Characters.IdOf(slot), cold, id, world.Characters.Next[slot].Position) { Refused = _refused });
        }
    }

    // First aid, splints, then carrying the wounded to a bed. Each runs only while someone needs it, so a medic does their normal work in between
    static readonly List<(TaskType Row, string? Site)> MedicJobs =
        [(TaskType.JobMedic, null), (TaskType.SplintJob, null), (TaskType.FindAndRescueIfTheresBeds, null), (TaskType.FindBedAndPutIn, null)];

    // The game looks for a bed only so far from where the medic stands. When they're left holding someone, this sends them to the nearest free bed
    // in the base. Never against an order from the player
    void PutInBed(World world, Person medic)
    {
        var cold = medic.Cold;
        if (_dropped.Contains(TaskType.FindBedAndPutIn) || cold.Carrying.IsNone || cold.OrderQueue.Count > 0 || world.SystemOf<BedSystem>() is not { } beds) return;
        if (cold.Running?.Row is TaskType.FindAndRescueIfTheresBeds or TaskType.LiftPerson or TaskType.FindBedAndPutIn or TaskType.PutSomeoneInBed) return;
        if (!world.Characters.TryResolveNext(cold.Carrying, out int body) || world.Characters.Cold(body) is not { IsPlayer: true, IsImprisoned: false }) return;
        if (beds.PuttingIn(medic.Id) || beds.FindForCarrier(world, medic.Slot) is not null) return;   // the game's own job can do it
        var bed = world.Fixtures.All
            .Where(f => f.Kind == FixtureKind.Bed && f.Bed.Function == TownBuildings.BedFunction && f.Occupants.Count == 0 && f.Owner == cold.Faction
                && !beds.Trips.Any(t => t.Bed == f.Id) && Vector3.DistanceSquared(medic.Position, f.Position) < WorkRange * WorkRange)
            .OrderBy(f => Vector3.DistanceSquared(medic.Position, f.Position)).ThenBy(f => f.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        if (bed is not null) PlayerOrders.Give(world, medic.Slot, new OrderEntry(TaskType.PutSomeoneInBed, beds) { Site = bed.Id }, queued: false, show: false);
    }

    // Every storage of the player's as a hauling job, the ones for what the most important stations make first
    List<(TaskType Row, string? Site)> Stores(World world, List<Station> stations)
    {
        int faction = Clan.Faction;
        var theirs = Town.Burning(world);
        theirs.UnionWith(Town.Stock(world));
        return [.. world.Machines.All
            .Where(m => !theirs.Contains(m.Site) && m.Data.IsStorageBuilding && m.Storage is not null && world.Buildings.Find(m.Site) is { Complete: true } site && site.Owner == faction)
            .OrderBy(m => stations.Where(s => s.Data.Output is { } made && m.Data.StorageLimit.Contains(made.Item)).Select(s => Rank(s.Data)).DefaultIfEmpty(int.MaxValue).Min())
            .ThenBy(m => m.Site, StringComparer.Ordinal)
            .Select(m => (TaskType.OperateStorage, (string?)m.Site))];
    }

    // The medic: the best at it, someone carrying a kit before someone a little better without. The hauler: whoever the skilled stations miss least
    void PickRoles(List<Person> people, List<Person> staying, List<Station> stations, List<(TaskType Row, string? Site)> stores)
    {
        if (!_roles || !staying.Exists(p => p.Lasting == _medic)) _medic = 0;
        if (!_roles || _dropped.Contains(TaskType.OperateStorage) || staying.Count < HaulerFrom || stores.Count == 0 || !staying.Exists(p => p.Lasting == _hauler)) _hauler = 0;
        if (!_roles) return;
        if (_medic == 0)
            _medic = people.Where(p => p.Lasting != _hauler && (people.Count == 1 || !_builders.Contains(p.Lasting))).OrderByDescending(p => p.Skill((int)StatsEnumerated.Medic) + (HasKit(p) ? 15 : 0)).ThenBy(p => p.Slot)
                .FirstOrDefault()?.Lasting ?? 0;
        if (_hauler != 0 || _dropped.Contains(TaskType.OperateStorage) || people.Count < HaulerFrom || stores.Count == 0) return;
        var skilled = stations.Where(s => !s.Dummy && s.Data.Stat > 0 && (s.Data.IsCrafting || s.Data.IsResearch || s.Data.Farm is not null)).Select(s => s.Data.Stat).Distinct().ToList();
        _hauler = people.Where(p => p.Lasting != _medic && !_builders.Contains(p.Lasting)).OrderBy(p => skilled.Count == 0 ? 0 : skilled.Max(p.Skill)).ThenBy(p => p.Slot).FirstOrDefault()?.Lasting ?? 0;
    }

    const int KitFunction = 1;   // the game's item function of a first aid kit

    static bool HasKit(Person p) => p.Cold.Inventory is { } bag
        && bag.Items.Concat(bag.Backpack?.Contents?.Items ?? Enumerable.Empty<Meitou.Simulation.Items.ItemInstance>()).Any(i => i.ItemFunction == KitFunction && i.Quantity > 0);

    // The player's finished stations that take an operator (machines, benches, farms, research) and training dummies, in the saved order; new
    // ones are added at the end with a default rule, gone ones dropped
    List<Station> Stations(World world)
    {
        int faction = Clan.Faction;
        var found = new Dictionary<string, (Machine Machine, string Name, Vector3 Position)>();
        foreach (var machine in world.Machines.All)
        {
            var data = machine.Data;
            if (!(data.IsTraining || data.Operable && !data.IsAutomatic || RunsItself(data))) continue;
            if (world.Buildings.Find(machine.Site) is not { Complete: true } site || site.Owner != faction) continue;
            found[machine.Site] = (machine, string.IsNullOrWhiteSpace(site.Name) ? data.Name : site.Name, site.Position);
        }

        _order.RemoveAll(c => !found.ContainsKey(c.Site) && !(world.Buildings.Find(c.Site) is { } site && site.Owner == faction));
        _unready.Clear();
        _unready.UnionWith(_order.Select(c => c.Site).Where(site => !found.ContainsKey(site)));
        foreach (var (siteId, (machine, _, _)) in found.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (_order.Exists(c => c.Site == siteId)) continue;
            var data = machine.Data;
            int firstDummy = _order.FindIndex(c => found.TryGetValue(c.Site, out var f) && f.Machine.Data.IsTraining);
            _order.Insert(data.IsTraining || firstDummy < 0 ? _order.Count : firstDummy, new StationConfig
            {
                Site = siteId,
                Rule = data.IsTraining ? StationRule.Below : data.Farm is not null || RunsItself(data) ? StationRule.Anyone : StationRule.Best,
                Threshold = data.IsTraining ? (int)data.OutputValue : 25,
                Workers = Math.Max(1, data.MaxOperators),
            });
        }

        return [.. _order.Where(c => found.ContainsKey(c.Site)).Select(c => new Station(c, found[c.Site].Machine, found[c.Site].Name, found[c.Site].Position)
            { Given = world.Buildings.Find(c.Site)?.CustomName is { Length: > 0 } given && given != found[c.Site].Name ? given : null })];
    }

    // The player's living people (no animals, prisoners or slaves), in slot order; the managed ones are returned, everyone in `all`
    List<Person> People(World world, out List<Person> all)
    {
        int faction = Clan.Faction;
        var table = world.Characters;
        all = [];
        for (int slot = 0; slot < table.HighWater; slot++)
        {
            if (Clan.Ours(world, slot) is not { IsPlayer: true, DiedTick: < 0, IsImprisoned: false } cold || cold.Faction != faction) continue;
            if (SquadRegistry.IsAnimal(cold) || cold.SlaveState != 0) continue;
            var id = table.IdOf(slot);
            // A squad that runs itself, like the townspeople of the Fiefdom mod: they get their jobs from whoever runs them
            if (world.Squads.Find(cold.SquadId) is { Independent: true })
            {
                ulong gone = world.LastingIds.GetOrGive(id).Value;
                _own.Remove(gone);
                _wrote.Remove(gone);
                _added.Remove(gone);
                _given.Remove(gone);
                continue;
            }
            all.Add(new Person(slot, id, cold, world.LastingIds.GetOrGive(id).Value, table.Next[slot].Position) { Refused = _refused });
        }
        return [.. all.Where(p => !_unmanaged.Contains(p.Lasting))];
    }

    // The town's stations go behind the others, so the places in the window's list are right. They keep their settings for when they're yours again
    void Last(HashSet<string> theirs)
    {
        var last = _order.Where(c => theirs.Contains(c.Site)).ToList();
        _order.RemoveAll(last.Contains);
        _order.AddRange(last);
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
        var configs = ordered.Select(s => s.Config).ToHashSet();
        _order.RemoveAll(configs.Contains);
        _order.InsertRange(0, ordered.Select(s => s.Config));

        foreach (var s in ordered)
        {
            s.Config.Rule = s.Auto ? StationRule.Anyone : s.Dummy ? StationRule.Below : s.Data.IsCrafting || s.Data.IsResearch ? StationRule.AtLeast : StationRule.Anyone;
            s.Config.Threshold = s.Dummy ? s.Cap : (int)CraftMinSkill;
            s.Config.Workers = s.Auto ? 1 : s.Dummy ? s.Max : s.Assigned.Count;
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
        var staffed = ordered.Where(s => !s.Dummy && !s.Auto && !(s.Config.Rule == StationRule.AtLeast && s.Data.Stat > 0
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

    // Whether a farm or food station feeds people: what it makes can be eaten, or ends up in something that can (cactus, wheat, flour). Cotton, hemp
    // and drinks don't. By the game's recipes and not by names, which are translated when the game isn't in English
    bool MakesFood(MachineData d)
    {
        if ((_food ??= Edible()) is not { } food) return true;
        if (d.Output is { } made) return food.Contains(made.Item);
        return d.Craft is not { Options.Count: > 0 } bench || bench.Options.Any(o => food.Contains(o.Item));
    }

    // Everything people can eat, cooked or raw, and everything it's made from
    HashSet<string>? _food;
    HashSet<string>? Edible()
    {
        if (population?.Data?.Db is not { } db) return null;
        var recipes = db.OfType(FcsRecordType.Item).SelectMany(item => item.GetReferences("ingredients").Select(part => (Made: item.StringId, From: part.TargetStringId))).ToList();
        foreach (var building in db.OfType(FcsRecordType.Building))
            if (MachineData.From(db, building) is { Output: { } made } machine) recipes.AddRange(machine.Inputs.Select(input => (made.Item, input.Item)));
        const int meal = 3, raw = 15;      // the game's "item function"
        var food = db.OfType(FcsRecordType.Item).Where(item => item.GetInt("item function") is meal or raw).Select(item => item.StringId).ToHashSet(StringComparer.Ordinal);
        int before;
        do
        {
            before = food.Count;
            foreach (var (made, from) in recipes)
                if (food.Contains(made)) food.Add(from);
        }
        while (food.Count > before);
        return food;
    }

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

            var picked = Ranked(station, free, Later(stations, i)).Take(want).ToList();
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
            StationRule.Anyone => ok.OrderByDescending(p => Suits(station, p, later)).ThenBy(p => p.Slot),
            StationRule.Lowest => ok.OrderBy(p => p.Skill(stat)).ThenBy(p => p.Slot),
            _ => ok.OrderByDescending(p => p.Skill(stat)).ThenBy(p => p.Slot),
        };
    }

    // How well someone suits a station by its rule, higher is better
    static float Suits(Station station, Person p, List<Station> later)
    {
        int stat = station.Data.Stat;
        return station.Config.Rule switch
        {
            StationRule.Anyone => p.Skill(stat) * (stat == (int)StatsEnumerated.Labouring ? LabourWeight : 1) - (later.Count == 0 ? 0 : later.Max(s => p.Skill(s.Data.Stat))),
            StationRule.Lowest => -p.Skill(stat),
            _ => p.Skill(stat),
        };
    }

    static List<Station> Later(List<Station> stations, int i) => [.. stations.Skip(i + 1).Where(s => !s.Dummy && s.Data.Stat != stations[i].Data.Stat
        && s.Data.Stat != (int)StatsEnumerated.Labouring
        && (s.Config.Rule is StationRule.Best or StationRule.AtLeast || s.Config.Rule == StationRule.Anyone && s.Config.Workers > 0))];

    // A place at a station. Bar: how well the person it was meant for suits it
    sealed class Seat(Station station, List<Station> later, Person person)
    {
        public readonly Station Station = station;
        public Person Person = person;
        readonly float _bar = Suits(station, person, later) - 2 - person.Skill(station.Data.Stat) / 10;

        // About as good there as the one it was meant for
        public bool Takes(Person p) => Fits(Station, p) && Suits(Station, p, later) >= _bar;
    }

    // Everyone back to the station they had, where that makes little difference. Assign starts over every time, so one person who comes or goes
    // (a builder who is done, someone knocked out) moved everybody one station along, and they ran across the base instead of working. The
    // stations that get people, and how many, stay as Assign had it. Each swap puts one person back for good, so this ends
    void Settle(List<Station> stations, List<Person> people)
    {
        var seats = new List<Seat>();
        for (int i = 0; i < stations.Count; i++)
        {
            if (stations[i].Assigned.Count == 0) continue;
            var later = Later(stations, i);
            seats.AddRange(stations[i].Assigned.Where(people.Contains).Select(p => new Seat(stations[i], later, p)));
        }
        bool Home(Person p, Station s) => _at.GetValueOrDefault(p.Lasting) == s.Config.Site;

        bool moved = true;
        while (moved)
        {
            moved = false;
            foreach (var person in people)
            {
                var now = seats.Find(x => x.Person == person);
                if (now is not null && Home(person, now.Station)) continue;
                var home = seats.Where(x => Home(person, x.Station) && !Home(x.Person, x.Station) && x.Takes(person) && (now is null || now.Takes(x.Person)))
                    .OrderBy(x => now is not null && Home(x.Person, now.Station) ? 0 : 1).FirstOrDefault();
                if (home is null) continue;
                if (now is not null) now.Person = home.Person;
                home.Person = person;
                moved = true;
            }
        }

        foreach (var station in stations)
        {
            station.Assigned.RemoveAll(people.Contains);
            station.Assigned.AddRange(seats.Where(x => x.Station == station).Select(x => x.Person));
        }
        _at.Clear();
        foreach (var seat in seats) _at[seat.Person.Lasting] = seat.Station.Config.Site;
    }

    static bool Fits(Station station, Person p)
    {
        float skill = p.Skill(station.Data.Stat);
        if (!p.Takes(station)) return false;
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
        var before = new Dictionary<string, ulong>(_filling);
        _filling.Clear();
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
                .Where(p => count[p.Id] == 0 && p.Takes(farm) && !farm.Assigned.Contains(p)
                    && stations.Find(s => s.Assigned.Contains(p)) is not { Config.Rule: StationRule.AtLeast or StationRule.Best })
                .OrderByDescending(p => p.IsAt(farm)).ThenByDescending(p => p.Skill(farm.Data.Stat)).ThenBy(p => p.Slot)
                .Take(Math.Max(0, crew));
            foreach (var helper in helpers)
            {
                count[helper.Id]++;
                if (!_fills.TryGetValue(helper.Id, out var list)) _fills[helper.Id] = list = [];
                list.Add(farm);
            }
        }

        var needy = stations.Where(s => !s.Dummy && s.Config.Rule != StationRule.Off && !s.Auto && s.Assigned.Count == 0 && Needs(s)).ToList();
        foreach (var station in needy)
        {
            var filler = people
                .Where(p => count[p.Id] < 2 && p.Takes(station))
                .OrderByDescending(p => before.GetValueOrDefault(station.Config.Site) == p.Lasting).ThenBy(p => count[p.Id])
                .ThenBy(p => stations.Find(s => s.Assigned.Contains(p)) is { Config.Rule: StationRule.AtLeast or StationRule.Best } ? 1 : 0)
                .ThenBy(p => stations.Find(s => s.Assigned.Contains(p)) is { } own ? p.Skill(own.Data.Stat) * (own.Data.Stat == (int)StatsEnumerated.Labouring ? LabourWeight : 1) : 0)
                .ThenBy(p => p.Slot)
                .FirstOrDefault();
            if (filler is null) continue;
            _filling[station.Config.Site] = filler.Lasting;
            count[filler.Id]++;
            if (!_fills.TryGetValue(filler.Id, out var list)) _fills[filler.Id] = list = [];
            list.Add(station);
        }
    }

    // A farm or producing machine with an empty input (a farm's water, a refinery's ore); crafting benches are left to their crafter
    static bool Needs(Station s) => (s.Data.Farm is not null || s.Data.Inputs.Count > 0 && !s.Data.IsCrafting) && s.Machine.HasEmptyInputs;

    // Works by itself, so it only needs someone to bring what it uses and take away what it makes. A well uses nothing, and whoever needs water
    // gets it there, so nobody has to look after it
    static bool RunsItself(MachineData data) => data.IsHauledAutomatic && data.Inputs.Count > 0;

    // Machines that work by themselves (Iron Refinery III) need no worker, but someone has to bring the ore and take the iron away. That's the
    // hauler when there is one, else whoever their own station misses least, on top of their own work. They keep it, so it doesn't hop around
    void Tend(List<Station> stations, List<Person> workers, Person? hauler)
    {
        var autos = stations.Where(s => s.Auto && s.Config.Rule != StationRule.Off).ToList();
        foreach (string gone in _tending.Keys.Where(site => !autos.Exists(s => s.Config.Site == site)).ToList()) _tending.Remove(gone);
        var count = new Dictionary<ulong, int>();
        foreach (var station in autos)
        {
            string site = station.Config.Site;
            var person = hauler is not null && hauler.Takes(station) ? hauler
                : _tending.TryGetValue(site, out ulong was) && workers.Find(p => p.Lasting == was && p.Takes(station)) is { } same ? same
                : workers.Where(p => p.Takes(station))
                    .OrderBy(p => count.GetValueOrDefault(p.Lasting))
                    .ThenBy(p => stations.Find(s => s.Assigned.Contains(p)) is { } own ? p.Skill(own.Data.Stat) * (own.Data.Stat == (int)StatsEnumerated.Labouring ? LabourWeight : 1) : 0)
                    .ThenBy(p => p.Slot).FirstOrDefault();
            if (person is null)
            {
                _tending.Remove(site);
                continue;
            }
            _tending[site] = person.Lasting;
            count[person.Lasting] = count.GetValueOrDefault(person.Lasting) + 1;
        }
    }

    // Bringing what the machine needs runs only while something is empty. What it made is taken away once it's half full, not one piece at a time
    IEnumerable<(TaskType Row, string? Site)> Tending(Person person, List<Station> stations)
    {
        var mine = stations.Where(s => s.Auto && _tending.GetValueOrDefault(s.Config.Site) == person.Lasting).ToList();
        foreach (var s in mine) yield return (TaskType.OperateStorage, s.Config.Site);
        foreach (var s in mine)
        {
            if (s.Machine.Output is { } made && (made.Count * 2 >= made.Recipe.Capacity || person.Cold.OperateSite == s.Config.Site && person.Cold.HaulSite is not null))
                yield return (TaskType.OperateAutomaticMachinery, s.Config.Site);
        }
    }

    // Whether someone could take a free place at this station, next to their own
    bool Open(Station s, Person p, Station? primary) =>
        s != primary && _fills.GetValueOrDefault(p.Id)?.Contains(s) != true && !s.Dummy && !s.Auto && s.Assigned.Count < s.Max && Fits(s, p);

    // Whether there's something to do there right now, as far as the station itself shows
    static bool HasWork(Station s) => s.Machine.Farm is { } farm ? farm.Status == FarmStatus.Harvest || s.Machine.HasEmptyInputs
        : !s.Machine.HasEmptyInputs && s.Machine.Output is not { Full: true };

    // The free places at stations with work, one for each person at most, and whoever has nothing to do at their own station first. When several
    // had the same mine as a backup, whoever left it for a moment came back to a full one, and they ran from mine to mine. Whoever is at a place stays,
    // also while they fetch something for it
    void Spares(List<Person> people, List<Station> stations)
    {
        _spare.Clear();
        var free = stations.ToDictionary(s => s, s => s.Max - s.Assigned.Count - _fills.Values.Count(f => f.Contains(s)));
        var own = people.ToDictionary(p => p, p => stations.Find(s => s.Assigned.Contains(p)));
        foreach (var person in people.OrderBy(p => own[p] is { Dummy: false } at && HasWork(at) ? 2 : free.Keys.Any(s => p.IsAt(s) && Open(s, p, own[p])) ? 0 : 1).ThenBy(p => p.Slot))
        {
            var spare = free.Where(x => x.Value > 0 && (HasWork(x.Key) || person.IsAt(x.Key)) && Open(x.Key, person, own[person])).Select(x => x.Key)
                .OrderByDescending(person.IsAt)
                .ThenByDescending(s => person.Cold.Jobs.Exists(j => j.Type == s.Row && j.Site == s.Config.Site))
                .ThenBy(s => Rank(s.Data)).ThenByDescending(s => free[s]).ThenByDescending(s => person.Skill(s.Data.Stat)).ThenBy(s => s.Config.Site, StringComparer.Ordinal)
                .FirstOrDefault();
            if (spare is null) continue;
            free[spare]--;
            _spare[person.Lasting] = spare;
        }
    }

    // A person's managed jobs: their station, the spare place they got, backups with room, then dummies they can still learn from
    (List<(TaskType Row, string Site)> Work, List<(TaskType Row, string Site)> Train) Jobs(Person person, List<Station> stations)
    {
        var jobs = new List<(TaskType, string)>();
        _fills.TryGetValue(person.Id, out var fills);
        if (fills is not null) jobs.AddRange(fills.Select(f => (f.Row, f.Config.Site)));
        if (person.Lasting != _hauler) jobs.AddRange(Tending(person, stations).Select(j => (j.Row, j.Site!)));
        var primary = stations.Find(s => s.Assigned.Contains(person));
        // A dummy as their station comes after real work, unless training ranks above work in the priorities
        if (primary is not null && (!primary.Dummy || TrainingFirst)) jobs.Add((primary.Row, primary.Config.Site));

        // Backups, for when their own station has nothing to do (a growing crop): first the stations with room highest in the priority order
        // (food first by default, so a farmer goes on to the next farm to water or harvest), then the ones that use what they're best at
        // (a strong labourer to the mine before the dummy). Skill alone sent every farmer to the mines: everyone's labouring beats farming
        var spare = _spare.GetValueOrDefault(person.Lasting);
        if (spare is not null) jobs.Add((spare.Row, spare.Config.Site));
        var open = stations
            .Select((s, index) => (Station: s, Index: index))
            .Where(x => Open(x.Station, person, primary) && !HasWork(x.Station) && x.Station != spare)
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
                if (!s.Dummy || !person.Takes(s) || s.Config.Rule == StationRule.Off || person.Skill(s.Data.Stat) >= s.Cap || jobs.Exists(j => j.Item2 == s.Config.Site)) continue;
                // Taken by the people it's the station of. Someone else training there in spare time would never leave, and they'd stand idle
                if (TrainingFirst && s.Assigned.Count >= s.Max && !s.Assigned.Contains(person)) continue;
                train.Add((s.Row, s.Config.Site));
            }
        }
        return (jobs, train);
    }

    // A managed character's job list: what the player added, the medic's, builder's or hauler's jobs, their station, its backups, then training.
    // The rest of their own jobs (guarding) wait in _own until it lets go of them. Nothing changes when the list already matches,
    // so the game isn't made to replan
    static void Write(World world, Person person, List<PermaJob> added, List<(TaskType Row, string? Site)> role, List<(TaskType Row, string Site)> work, List<(TaskType Row, string Site)> train)
    {
        var cold = person.Cold;
        var wanted = added.Concat(role.Select(j => j.Site is { } site ? new PermaJob(j.Row, site) : PermaJob.Untargeted(j.Row)))
            .Concat(work.Select(w => new PermaJob(w.Row, w.Site)))
            .Concat(train.Select(t => new PermaJob(t.Row, t.Site)))
            .DistinctBy(j => (j.Type, j.Site, j.Character))
            // The same job as before keeps what the player set on it, like where to haul to
            .Select(j => cold.Jobs.Find(o => (o.Type, o.Site, o.Character) == (j.Type, j.Site, j.Character)) ?? j)
            .ToList();
        SetJobs(world, person.Slot, cold, wanted);
    }

    static void SetJobs(World world, int slot, CharacterCold cold, List<PermaJob> wanted)
    {
        if (wanted.Select(j => (j.Type, j.Site, j.Character)).SequenceEqual(cold.Jobs.Select(j => (j.Type, j.Site, j.Character)))) return;

        // What they're on now is kept as a place in the list, so it has to move along. When that job is gone they stop, or they'd stay at it
        // for as long as the new job in the same place can be done
        var run = cold.Running is { Source: TaskSource.Job, Implicit: false, Job: >= 0 } on ? on : null;
        var was = run is not null && run.Job < cold.Jobs.Count ? cold.Jobs[run.Job] : null;
        var orders = cold.Orders;
        cold.Jobs.Clear();
        foreach (var job in wanted)
        {
            // Restore keeps the job's own fields and adds no companion; a job it refuses (none should be) is put back as it was
            if (!PermaJobs.Restore(cold, job.Type, job) && !cold.Jobs.Contains(job)) cold.Jobs.Add(job);
        }
        if (run is not null)
        {
            int now = was is null ? -1 : cold.Jobs.FindIndex(j => (j.Type, j.Site, j.Character) == (was.Type, was.Site, was.Character));
            var task = (CharacterTask)world.Characters.Next[slot].Task;
            if (now < 0 && task is CharacterTask.Operate or CharacterTask.Haul && run.Runs(task)) TaskStart.End(world, slot, TaskEnd.Done);
            else if (cold.Running is { } still) cold.Running = still with { Job = now };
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
            var cold = Clan.Ours(world, slot);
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
            if (Clan.Ours(world, slot) is not { IsPlayer: true, Operating: true, OperateSite: { } siteId, Stats: { } stats } cold) continue;
            if (world.Machines.Find(siteId) is not { Data: { IsTraining: true } data }) continue;
            if (data.Stat != (int)StatsEnumerated.MeleeAttack || cold.Fighter?.Weapon is not { } weapon) continue;

            var skill = weapon.Skill;
            float amount = world.FrameSeconds(world.TickSeconds) * ProductionSystem.TrainingRate * WeaponXpShare;
            if (amount > 0) stats.Gain(skill, amount, data.OutputValue);
        }
    }

    void Publish(World world, List<Station> stations, List<Person> everyone, List<Person> managed, List<Person> near, bool building)
    {
        var views = stations.Select(s => new StationView(s.Config.Site, s.Shown, SkillName(s.Data.Stat), s.Dummy, s.Cap, s.Max, s.Config.Rule,
            s.Config.Threshold, s.Config.Workers,
            [.. (s.Auto ? everyone.Where(p => _enabled && _tending.GetValueOrDefault(s.Config.Site) == p.Lasting) : s.Assigned).Select(p => (p.Cold.Name, (int)p.Skill(s.Data.Stat)))])
            { Auto = s.Auto, Type = s.Given is null ? "" : s.Name }).ToList();
        // In the order of the squad tabs
        var squads = everyone.Select(p => p.Cold.SquadId).Distinct().Select(id => world.Squads.Find(id)).OfType<Squad>()
            .OrderBy(q => q.Index).ThenBy(q => q.Id).Select((q, i) => (Squad: q, Place: i)).ToDictionary(x => x.Squad.Id, x => (x.Squad.Name, x.Place));

        var people = everyone.OrderBy(p => squads.TryGetValue(p.Cold.SquadId, out var q) ? q.Place : int.MaxValue).ThenBy(p => p.Slot).Select(p =>
        {
            bool isManaged = managed.Contains(p);
            string doing = !isManaged || !_enabled ? "Not managed"
                : !near.Contains(p) ? "Away from base"
                : p.Down ? "Knocked out"
                : p.Off ? "Jobs switched off"
                : stations.Find(s => s.Assigned.Contains(p)) is { } at ? at.Shown
                : _autoTrain && stations.Exists(s => s.Dummy && s.Config.Rule != StationRule.Off && p.Skill(s.Data.Stat) < s.Cap) ? "Training"
                : "Free";
            if (isManaged && _enabled && p.Lasting == _hauler) doing = "Hauler";
            if (isManaged && _enabled && p.Lasting == _medic) doing = HasKit(p) ? "Medic, " + doing : "Medic (needs a kit), " + doing;
            bool builder = isManaged && _enabled && _builders.Contains(p.Lasting);
            if (builder) doing = building ? "Builder" : "Builder, " + doing;
            return new PersonView(p.Lasting, p.Id, p.Cold.Name, isManaged, doing) { Builder = builder, Engineering = (int)p.Skill((int)StatsEnumerated.Engineering),
                Squad = squads.TryGetValue(p.Cold.SquadId, out var squad) ? string.IsNullOrWhiteSpace(squad.Name) ? $"Squad {squad.Place + 1}" : squad.Name : "No squad", SquadId = p.Cold.SquadId };
        }).ToList();

        Published = new WorkView(_enabled, _autoTrain, _weaponXp, _autoPlan, _supply, views, people) { Categories = [.. _categories], Roles = _roles,
            Builders = !_build ? BuilderMode.Off : _pickedBuilders.Count > 0 ? BuilderMode.Picked : BuilderMode.Auto, Building = _enabled && building };

        if (debugPath is not null && Clan.First) Dump(stations, everyone, managed);
    }

    // The debug dump: every solve rewrites debug.txt in the mod's folder with each station's rule and workers, and each person's work skills,
    // where they are assigned, what they are doing right now and their job list. Read by hand (or by Claude) to check the assignments
    void Dump(List<Station> stations, List<Person> everyone, List<Person> managed)
    {
        try
        {
            var names = stations.ToDictionary(s => s.Config.Site, s => s.Shown);
            string Site(string? id) => id is null ? "-" : names.TryGetValue(id, out var n) ? n : id;
            var lines = new List<string>
            {
                $"work manager debug, written {DateTime.Now:HH:mm:ss}",
                $"managing {_enabled}, auto plan {_autoPlan}, keep topped up {_supply}, auto-train {_autoTrain}, weapon XP {_weaponXp}, medic and hauler {_roles}, builders {(_build ? _builders.Count : "off")}{(Published.Building ? " (building)" : "")}; {stations.Count} stations, "
                    + $"{managed.Count} managed of {everyone.Count} people",
                "",
                "STATIONS (priority order): rule, workers wanted/max, assigned",
            };
            for (int i = 0; i < stations.Count; i++)
            {
                var s = stations[i];
                lines.Add($"{i + 1,3}. {s.Shown} [{(s.Given is null ? "" : s.Name + ", ")}{SkillName(s.Data.Stat)}, {Kind(s.Data).ToString().ToLowerInvariant()}{(s.Dummy ? $", cap {s.Cap}" : "")}] "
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
                lines.Add($"- {p.Cold.Name}{(managed.Contains(p) ? "" : " (not managed)")}{(p.Lasting == _medic ? " (medic)" : p.Lasting == _hauler ? " (hauler)" : "")}{(_builders.Contains(p.Lasting) ? " (builder)" : "")}");
                lines.Add($"    skills: {skills}");
                if (_fills.TryGetValue(p.Id, out var fill)) lines.Add($"    filling or harvesting first: {string.Join(", ", fill.Select(f => f.Shown))}");
                lines.Add($"    assigned: {at?.Shown ?? "nothing"}; now: {p.Cold.Running?.Row} {(p.Cold.Operating ? "operating " + Site(p.Cold.OperateSite) : "not operating")}");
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

    static void Job(BinaryWriter w, OwnJob j)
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

    static OwnJob Job(BinaryReader r)
    {
        var type = (TaskType)r.ReadInt32();
        string site = r.ReadString();
        return new OwnJob(type, site.Length == 0 ? null : site, new Hand(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32()), r.ReadUInt64());
    }

    static void Lists(BinaryWriter w, Dictionary<ulong, List<OwnJob>> lists)
    {
        w.Write(lists.Count);
        foreach (var (id, jobs) in lists.OrderBy(pair => pair.Key))
        {
            w.Write(id);
            w.Write(jobs.Count);
            foreach (var j in jobs) Job(w, j);
        }
    }

    static void Lists(BinaryReader r, Dictionary<ulong, List<OwnJob>> lists)
    {
        for (int i = r.ReadInt32(); i > 0; i--)
        {
            var list = lists[r.ReadUInt64()] = [];
            for (int j = r.ReadInt32(); j > 0; j--) list.Add(Job(r));
        }
    }

    public void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        w.Write(11);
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
            foreach (var j in jobs ?? []) Job(w, j);
        }
        w.Write(_given.Count);
        foreach (ulong id in _given.Order()) w.Write(id);
        w.Write(_build);
        w.Write(_pickedBuilders.Count);
        foreach (ulong id in _pickedBuilders.Order()) w.Write(id);
        w.Write(_builders.Count);
        foreach (ulong id in _builders) w.Write(id);
        w.Write(_buildUntil);
        w.Write(_tending.Count);
        foreach (var (site, id) in _tending.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            w.Write(site);
            w.Write(id);
        }
        w.Write(_dropped.Count);
        foreach (var type in _dropped.Order()) w.Write((int)type);
        Lists(w, _wrote);
        Lists(w, _added);
        w.Write(_refused.Count);
        foreach (var (id, site) in _refused.OrderBy(x => x.Person).ThenBy(x => x.Site, StringComparer.Ordinal))
        {
            w.Write(id);
            w.Write(site);
        }
        w.Write(_at.Count);
        foreach (var (id, site) in _at.OrderBy(pair => pair.Key))
        {
            w.Write(id);
            w.Write(site);
        }
        w.Write(_filling.Count);
        foreach (var (site, id) in _filling.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            w.Write(site);
            w.Write(id);
        }
    }

    public void Read(Stream stream)
    {
        using var r = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        int version = r.ReadInt32();
        if (version is not (1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10 or 11)) return;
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
            for (int j = 0; j < jobs; j++) list.Add(Job(r));
        }
        int given = version < 7 ? 0 : r.ReadInt32();
        for (int i = 0; i < given; i++) _given.Add(r.ReadUInt64());
        (_build, _buildUntil) = (version < 8 || r.ReadBoolean(), 0);   // older saves start with the work manager picking
        _pickedBuilders.Clear();
        _builders.Clear();
        if (version >= 8)
        {
            for (int i = r.ReadInt32(); i > 0; i--) _pickedBuilders.Add(r.ReadUInt64());
            for (int i = r.ReadInt32(); i > 0; i--) _builders.Add(r.ReadUInt64());
            _buildUntil = r.ReadInt64();
        }
        _tending.Clear();
        for (int i = version < 9 ? 0 : r.ReadInt32(); i > 0; i--) _tending[r.ReadString()] = r.ReadUInt64();
        _oldRoles = version < 9;
        _wrote.Clear();
        _dropped.Clear();
        for (int i = version < 9 ? 0 : r.ReadInt32(); i > 0; i--) _dropped.Add((TaskType)r.ReadInt32());
        _wipedRoles.Clear();
        if (version < 10) _wipedRoles.UnionWith(_own.Keys);
        _added.Clear();
        _refused.Clear();
        if (version >= 10)
        {
            Lists(r, _wrote);
            Lists(r, _added);
            for (int i = r.ReadInt32(); i > 0; i--) _refused.Add((r.ReadUInt64(), r.ReadString()));
        }
        _at.Clear();
        for (int i = version < 11 ? 0 : r.ReadInt32(); i > 0; i--) _at[r.ReadUInt64()] = r.ReadString();
        _filling.Clear();
        for (int i = version < 11 ? 0 : r.ReadInt32(); i > 0; i--) _filling[r.ReadString()] = r.ReadUInt64();
        _wiped.Clear();
        if (version >= 7) return;
        _wiped.UnionWith(_own.Keys);
        if (_medic != 0) _given.Add(_medic);
    }
}
