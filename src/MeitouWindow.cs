using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Modding;
using Meitou.Game.Ui.Kit;

namespace WorkManager;

// The work manager as a native Meitou window (the game's own HUD style: plates, wells, forged buttons), opened from a WORK pill above the
// Command Dock. Same content as the classic window: toolbar, stations by priority on the left, the chosen station's settings and everyone's
// work on the right. Every change goes through WorkUi, which sends it to the simulation as a WorkEdit
static class MeitouWindow
{
    const string Id = "work";
    const float Width = 960, Height = 680;

    internal static string PanelId => Id;

    public static void Register(ModContext context, WorkUi ui)
    {
        // OpenWindow finds the window under its plain name since Meitou 0.47, and under the long one before that. Only one of the two ever opens
        foreach (string name in new[] { Id, "mod:" + context.Id + ":" + Id })
            context.MeitouUi.AddPanel(name, new MeitouPanelOptions("Work manager", Width, Height), (_, canvas, rect) => Draw(ui, canvas, rect));
        ModMenu.Add(context, "work", 10, quick: false, (canvas, rect, menu) =>
        {
            bool open = context.Interface.IsWindowOpen(Id);
            bool pressed = canvas.Button("work-pill", rect, menu ? "Work manager" : "Work", selected: open, tooltip: "Rank stations and choose who works where");
            if (pressed) ui.Toggle();
            return pressed;
        });
    }

    static void Draw(WorkUi ui, IMeitouCanvas c, UiRect r)
    {
        var view = WorkSystem.Published;
        float s = c.Scale, pad = 12 * s, gap = 16 * s;
        var t = c.Tokens;

        // The switches in three groups: everything on or off, what gets planned, and training
        float barH = 28 * s, inside = 6 * s, between = 22 * s, bw = (r.Width - 2 * pad - 3 * inside - 2 * between) / 6, x = r.X + pad, y = r.Y + pad * 0.6f;
        void Next(string flag, string label, bool on, string tooltip, bool last = false)
        {
            if (c.StanceToggle("flag-" + flag, new UiRect(x, y, bw, barH), label, on, tooltip: tooltip)) ui.ToggleFlag(flag);
            x += bw + (last ? between : inside);
        }
        Next("enabled", "Managing", view.Enabled, "The work manager gives people their jobs. Off: everyone gets their own jobs back", last: true);
        Next("plan", "Auto plan", view.AutoPlan, "The work manager orders the stations and sets their rules and workers itself, from your stations and people. "
            + "Moving a station or changing its rule turns this off");
        Next("supply", "Topped up", view.Supply, "A farm out of water or a machine with an empty input that nobody works gets someone to fill it first, before they go back "
            + "to their own work");
        Next("roles", "Medic, hauler", view.Roles, "Your best medic also treats and rescues people, and in a base of six or more one person hauls to storage. The medic has to carry a first aid kit", last: true);
        Next("train", "Auto-train", view.AutoTrain, "People with nothing to do train on your dummies until they reach each dummy's cap");
        Next("xp", "Weapon XP", view.WeaponXp, "At a melee attack dummy, the weapon you hold also gains skill, up to the dummy's cap");

        float top = Priorities(c, ui, view, r.X + pad, y + barH + 14 * s, r.Width - 2 * pad) + 14 * s, bottom = r.Y + r.Height - pad;
        float leftW = (r.Width - 2 * pad - gap) * 0.52f, rightX = r.X + pad + leftW + gap, rightW = r.X + r.Width - pad - rightX;
        Stations(c, ui, view, new UiRect(r.X + pad, top, leftW, bottom - top), t);

        float detailH = (bottom - top) * (ui.Selected == JailersRow && Jailers.Available ? 0.7f : 0.56f);   // the prisoners need the room
        Detail(c, ui, view, new UiRect(rightX, top, rightW, detailH), t);
        People(c, ui, view, new UiRect(rightX, top + detailH + gap, rightW, bottom - top - detailH - gap), t);
    }

    static Category? _picked;   // the category picked up to move, if any
    static Category? _madeWith;
    static WorkView? _madeFor;
    static (string, string?)[] _presets = [], _order = [];

    // Two rows under the toolbar: focus presets, then the categories in priority order. Returns the y below them
    static float Priorities(IMeitouCanvas c, WorkUi ui, WorkView view, float x, float y, float width)
    {
        float s = c.Scale, h = 26 * s, gap = 6 * s, labelW = 74 * s;
        // The same texts every frame, so they're only made again when something changed
        if (!ReferenceEquals(view, _madeFor) || _picked != _madeWith)
        {
            (_madeFor, _madeWith) = (view, _picked);
            string auto = view.AutoPlan ? "" : ". Turns the auto plan on";
            _presets = [.. Categories.Presets.Select(p => (p.Name, (string?)(p.Tooltip + auto)))];
            _order = [.. view.Categories.Select((category, i) => ($"{i + 1}  {Categories.Label(category)}",
                (string?)((_picked is null ? $"{Categories.Describe(category)}. Click to pick it up, then click where it should go" : $"Move {Categories.Label(_picked.Value).ToLowerInvariant()} here") + auto)))];
        }

        Look.Heading(c, "Focus", x, y + 7 * s);
        int preset = Look.Options(c, "preset", new UiRect(x + labelW, y, width - labelW, h), _presets,
            Array.FindIndex(Categories.Presets, p => view.Categories.SequenceEqual(p.Order)));
        if (preset >= 0) ui.SetCategories(Categories.Presets[preset].Order);
        y += h + 8 * s;

        // Click a category to pick it up, then click where it should go (the canvas has no drag and drop for mods)
        Look.Heading(c, "Order", x, y + 7 * s);
        int n = view.Categories.Count;
        if (_picked is { } p && !view.Categories.Contains(p)) _picked = null;
        int pressed = Look.Options(c, "cat", new UiRect(x + labelW, y, width - labelW, h), _order,
            _picked is { } held ? view.Categories.ToList().IndexOf(held) : -1);
        y += h + 5 * s;
        if (_picked is null) c.Text("1 gets people first. To change it, click one and then the place it should have.", x + labelW, y, 11, c.Tokens.GreyedBright);
        else
        {
            float after = c.Text($"Now click the place {Categories.Label(_picked.Value).ToLowerInvariant()} should have.", x + labelW, y, 11, c.Tokens.BrassLight);
            if (c.Button("putback", new UiRect(x + labelW + after + 10 * s, y - 2 * s, 74 * s, 19 * s), "Put back")) _picked = null;
        }
        if (pressed >= 0)
        {
            if (_picked is { } moving) ui.MoveCategory(moving, pressed);
            _picked = _picked is null ? view.Categories[pressed] : null;
        }
        return y + 16 * s;
    }

    const string JailersRow = "#jailers", BuildersRow = "#builders";   // the selected row when it's the jailers or builders, not a station

    static void Stations(IMeitouCanvas c, WorkUi ui, WorkView view, UiRect r, UiTokens t)
    {
        float s = c.Scale, headH = 20 * s, rowH = 27 * s, y = r.Y;
        string? chosen = ui.Selected ?? view.Stations.FirstOrDefault()?.Site;

        // The jobs that aren't at a station, on their own
        Look.Heading(c, "Jobs", r.X, y);
        y += headH;
        float half = Jailers.Available ? (r.Width - 6 * s) / 2 : r.Width;
        if (Jailers.Available)
        {
            int count = view.People.Count(p => Jailers.Has(p.Id));
            string right = Jailers.Mode switch { Jailers.Break => "Break", Jailers.WinOver => "Win over", _ => "off" };
            if (Jailers.Mode != Jailers.Off) right += count == 0 ? ", auto" : $", {count}";
            Job(JailersRow, "Jailers", right, r.X, "Who looks after your prisoners, and how (from the Recruit mod)");
        }
        Job(BuildersRow, "Builders", view.Builders == BuilderMode.Off ? "off"
            : $"{(view.Building ? "building" : view.Builders == BuilderMode.Auto ? "auto" : "picked")}, {view.People.Count(p => p.Builder)}", r.X + r.Width - half, "Who builds and repairs. Everyone else keeps working");
        void Job(string id, string name, string right, float x, string tooltip)
        {
            var row = new UiRect(x, y, half, rowH);
            if (Look.Row(c, id, row, chosen == id, tooltip)) ui.Selected = id;
            c.Text(name, row.X + 9 * s, row.Y + 7 * s, 12, chosen == id ? t.PaperLight : t.Main);
            Look.Right(c, right, row.X + row.Width - 9 * s, row.Y + 7 * s, 11, t.GreyedBright);
        }
        y += rowH + 14 * s;

        Look.Heading(c, "Stations, most important first", r.X, y);
        if (view.AutoPlan) Look.Right(c, "Ordered by the auto plan", r.X + r.Width, y, 11, t.GreyedBright);
        y += headH;
        var well = new UiRect(r.X, y, r.Width, r.Y + r.Height - y);
        if (view.Stations.Count == 0)
        {
            c.Well(well);
            c.Text("No finished stations yet. Build a bench, farm or training dummy.", well.X + 10 * s, well.Y + 10 * s, 12, t.Main);
            return;
        }
        Look.List(c, "stations", well, view.Stations.Count, rowH, (i, row) =>
        {
            var st = view.Stations[i];
            bool on = st.Site == chosen;
            int want = Math.Min(st.Workers, st.MaxWorkers);
            string fill = st.Rule == StationRule.Off ? "off" : st.Auto ? st.Assigned.Count == 0 ? "nobody" : Look.Fit(c, st.Assigned[0].Name, 62 * s, 11) : want == 0 ? "none" : $"{st.Assigned.Count} of {want}";
            if (Look.Row(c, "pick" + i, row, on, st.Auto ? $"{WorkUi.Plain(st.Called)}: works by itself, someone brings what it needs" : $"{WorkUi.Plain(st.Called)}: uses {st.Skill}" + (st.Dummy ? $", trains up to {st.Cap}" : ""))) ui.Selected = st.Site;
            // Number, name, rule and workers each in their own column
            float ty = row.Y + (row.Height - 13 * s) / 2, right = row.X + row.Width - 9 * s, rule = right - 144 * s;
            Look.Right(c, (i + 1).ToString(CultureInfo.InvariantCulture), row.X + 26 * s, ty, 11, t.GreyedBright);
            c.Text(Look.Fit(c, st.Name, rule - row.X - 42 * s, 12), row.X + 35 * s, ty, 12, on ? t.PaperLight : t.Main);
            if (st.Rule != StationRule.Off) c.Text(st.Auto ? "Works by itself" : Rules.Label(st.Rule, st.Threshold), rule, ty, 11, t.GreyedBright);
            Look.Right(c, fill, right, ty, 11, st.Rule != StationRule.Off && st.Assigned.Count < (st.Auto ? 1 : want) ? t.BrassLight : t.GreyedBright);
        });
    }

    static void Detail(IMeitouCanvas c, WorkUi ui, WorkView view, UiRect r, UiTokens t)
    {
        float s = c.Scale, pad = 10 * s, line = 22 * s;
        if (ui.Selected == JailersRow && Jailers.Available)
        {
            JailerDetail(c, view, r, t);
            return;
        }
        if (ui.Selected == BuildersRow)
        {
            BuilderDetail(c, ui, view, r, t);
            return;
        }
        c.Well(r);
        var st = view.Stations.FirstOrDefault(x => x.Site == ui.Selected) ?? view.Stations.FirstOrDefault();
        if (st is null) return;
        ui.Selected = st.Site;     // also when the chosen one is gone

        float x = r.X + pad, w = r.Width - 2 * pad, y = r.Y + pad;
        // Moving it is done here and not on every line, so the buttons stay under the mouse while the station moves
        float moveW = 98 * s;
        int place = view.Stations.ToList().IndexOf(st);
        string auto = view.AutoPlan ? ". Turns the auto plan off" : "";
        c.Text(Look.Fit(c, st.Name, w - 2 * moveW - 16 * s, 15), x, y, 15, t.BrassLight);
        if (c.Button("up", new UiRect(x + w - 2 * moveW - 5 * s, y, moveW, 26 * s), "Move up", disabled: place <= 0, tooltip: "More important" + auto)) ui.Move(st.Site, -1);
        if (c.Button("down", new UiRect(x + w - moveW, y, moveW, 26 * s), "Move down", disabled: place >= view.Stations.Count - 1, tooltip: "Less important" + auto)) ui.Move(st.Site, +1);
        y += 21 * s;
        c.Text($"Number {place + 1}. {(st.Type.Length > 0 ? st.Type + ". " : "")}" + (st.Auto ? "Works by itself" : st.Dummy ? $"Trains {st.Skill.ToLowerInvariant()} up to {st.Cap}" : $"Uses {st.Skill.ToLowerInvariant()}"), x, y, 12, t.GreyedBright);
        y += 28 * s;
        if (st.Auto)
        {
            AutoDetail(c, ui, st, x, y, w, t);
            return;
        }
        Look.Heading(c, "Who works here", x, y);
        y += 18 * s;

        float bw = (w - 2 * 5 * s) / 3, bh = 26 * s;
        for (int i = 0; i < Rules.All.Length; i++)
        {
            var rule = Rules.All[i];
            var rect = new UiRect(x + i % 3 * (bw + 5 * s), y + i / 3 * (bh + 5 * s), bw, bh);
            if (Look.Option(c, "rule" + rule, rect, RuleButton(rule), rule == st.Rule,
                RuleTooltip(rule) + (view.AutoPlan ? ". Changing it turns the auto plan off" : "")))
                ui.SetRule(v => v with { Rule = rule });
        }
        y += 2 * (bh + 5 * s) + 6 * s;

        if (st.Rule is StationRule.AtLeast or StationRule.Below)
        {
            Stepper(c, "thr", "Skill threshold", st.Threshold.ToString(CultureInfo.InvariantCulture), new UiRect(x, y, w, line),
                () => ui.SetRule(v => v with { Threshold = Math.Max(0, v.Threshold - 5) }),
                () => ui.SetRule(v => v with { Threshold = Math.Min(100, v.Threshold + 5) }), t);
            y += line + 4 * s;
        }
        if (st.Rule != StationRule.Off)
        {
            Stepper(c, "wrk", "Workers", $"{Math.Min(st.Workers, st.MaxWorkers)} of {st.MaxWorkers}", new UiRect(x, y, w, line),
                () => ui.SetRule(v => v with { Workers = Math.Max(0, v.Workers - 1) }),
                () => ui.SetRule(v => v with { Workers = Math.Min(v.MaxWorkers, v.Workers + 1) }), t);
            y += line + 12 * s;
        }

        Look.Heading(c, "Working here now", x, y);
        y += 18 * s;
        if (st.Assigned.Count == 0)
            c.Text(st.Rule == StationRule.Off ? "Nobody: this station is off" : "Nobody fits the rule", x, y, 12, t.GreyedBright);
        foreach (var (name, skill) in st.Assigned)
        {
            if (y + line > r.Y + r.Height - pad) break;
            c.KeyValue(new UiRect(x, y, w, line), name, $"{st.Skill} {skill}");
            y += line;
        }
    }

    // A machine that works by itself only needs someone to bring what it uses and take away what it makes
    static void AutoDetail(IMeitouCanvas c, WorkUi ui, StationView st, float x, float y, float w, UiTokens t)
    {
        float s = c.Scale;
        Look.Heading(c, "Look after it", x, y);
        y += 18 * s;
        int pick = Look.Options(c, "tend", new UiRect(x, y, w, 26 * s), [("On", "Someone brings what it needs and takes away what it makes"), ("Off", "Nobody goes there")],
            st.Rule == StationRule.Off ? 1 : 0);
        if (pick >= 0) ui.SetRule(v => v with { Rule = pick == 0 ? StationRule.Anyone : StationRule.Off });
        y += 36 * s;
        bool off = st.Rule == StationRule.Off;
        c.Text(off ? "Nobody brings anything here or takes anything away." : "Someone brings what it needs and takes away what it makes.", x, y, 12, t.GreyedBright);
        y += 17 * s;
        c.Text(off ? "It stops when it runs out or fills up." : "They do their normal work in between.", x, y, 12, t.GreyedBright);
        if (off) return;
        y += 28 * s;
        Look.Heading(c, "Who does it now", x, y);
        y += 18 * s;
        c.Text(st.Assigned.Count > 0 ? Look.Fit(c, st.Assigned[0].Name, w, 12) : "Nobody", x, y, 12, st.Assigned.Count > 0 ? t.Main : t.GreyedBright);
    }

    // Who builds: nobody, the work manager's pick, or the player's. Clicking a person starts from who builds now
    static void BuilderDetail(IMeitouCanvas c, WorkUi ui, WorkView view, UiRect r, UiTokens t)
    {
        float s = c.Scale, x = r.X, w = r.Width, y = r.Y;
        c.Text("Builders", x, y, 15, t.BrassLight);
        y += 26 * s;
        int mode = Look.Options(c, "build", new UiRect(x, y, w, 26 * s), [("Auto", "Picks good engineers your stations can spare: one, and one more for every 8 people"),
            ("Off", "Nobody builds or repairs by themselves")], view.Builders switch { BuilderMode.Auto => 0, BuilderMode.Off => 1, _ => -1 });
        if (mode >= 0) ui.SetBuilders(mode == 0);
        y += 32 * s;
        c.Text(view.Builders switch
        {
            BuilderMode.Off => "Nobody builds or repairs by themselves.",
            BuilderMode.Picked => "The people you picked build and repair.",
            _ => "Good engineers your stations can spare build and repair.",
        }, x, y, 12, t.GreyedBright);
        y += 17 * s;
        c.Text("With nothing to build they do normal work.", x, y, 12, t.GreyedBright);
        y += 24 * s;

        var well = new UiRect(r.X, y, r.Width, r.Y + r.Height - y);
        var people = view.People.Where(p => p.Managed).OrderByDescending(p => p.Engineering).ToList();
        Look.List(c, "builder-people", well, people.Count, 26 * s, (i, row) =>
        {
            var p = people[i];
            if (Look.TickRow(c, "build" + p.Id, row, "Builder", p.Builder, tooltip: p.Builder ? "Click to take the job away" : "Click to make them a builder")) ui.SetBuilder(p.Id, !p.Builder);
            float ty = row.Y + (row.Height - 13 * s) / 2, skill = row.X + row.Width - 210 * s;
            c.Text(Look.Fit(c, p.Name, skill - row.X - 16 * s, 12), row.X + 9 * s, ty, 12, p.Builder ? t.PaperLight : t.Main);
            c.Text($"Engineering {p.Engineering}", skill, ty, 12, t.GreyedBright);
        });
    }

    static readonly (int Mode, string Name, string Text, string Tooltip)[] JailerModes =
    [
        (Jailers.Break, "Break", "Kept hungry, but awake, until they give in.",
            "Just enough food to stay awake, so they keep starving and their despair grows. Wounds still get treated"),
        (Jailers.WinOver, "Win over", "Fed the best food you have. Better food, more loyalty.",
            "Hungry prisoners get the best food in storage and wounds get treated, so their loyalty grows"),
        (Jailers.Off, "Off", "Jailers leave your prisoners alone. They can starve.", "Nobody feeds, treats or recruits prisoners"),
    ];

    // How prisoners are handled, then each prisoner and who looks after them; the changes go to the Recruit mod
    static void JailerDetail(IMeitouCanvas c, WorkView view, UiRect r, UiTokens t)
    {
        float s = c.Scale, rowH = 26 * s, gap = 5 * s, x = r.X, w = r.Width, y = r.Y;
        c.Text("Jailers", x, y, 15, t.BrassLight);
        y += 24 * s;
        Look.Heading(c, "Your prisoners", x, y);
        y += 18 * s;
        int mode = Jailers.Mode;
        int press = Look.Options(c, "jailmode", new UiRect(x, y, w, 26 * s), [.. JailerModes.Select(m => (m.Name, (string?)m.Tooltip))], Array.FindIndex(JailerModes, m => m.Mode == mode));
        if (press >= 0) Jailers.SetMode(JailerModes[press].Mode);
        y += 32 * s;
        c.Text(JailerModes.First(m => m.Mode == mode).Text, x, y, 12, t.GreyedBright);
        y += 22 * s;

        // One scroll well: the prisoners, then who looks after them
        var prisoners = Jailers.Prisoners;
        bool asks = Jailers.Asks;
        float head = 22 * s, cellH = 48 * s;
        var well = new UiRect(r.X, y, r.Width, r.Y + r.Height - y);
        float content = 2 * head + 3 * gap + Math.Max(1, prisoners.Count) * (cellH + gap) + view.People.Count * (rowH + gap);
        float offset = c.BeginScrollWell("jailer-people", well, content);
        float left = well.X + 8 * s, right = well.X + well.Width - 18 * s;
        y = well.Y + gap - offset;
        bool Shows(float height) => y >= well.Y && y + height <= well.Y + well.Height;   // the game's buttons ignore the well's clip, so only whole rows

        if (Shows(head)) Look.Heading(c, "In your cages", left, y + 2 * s);
        y += head;
        if (prisoners.Count == 0)
        {
            if (Shows(rowH)) c.Text("Nobody yet", left, y + 4 * s, 12, t.GreyedBright);
            y += cellH + gap;
        }
        for (int i = 0; i < prisoners.Count; i++, y += cellH + gap)
        {
            if (!Shows(cellH)) continue;
            var p = prisoners[i];
            bool ready = p.HoursLeft == 0;
            float joinW = 90 * s, winW = 74 * s, breakW = 56 * s, g = 5 * s, at = right - joinW;
            if (ready && !p.Approved)
            {
                if (c.PaperButton("join" + i, new UiRect(at, y, joinW, rowH), "Recruit", tooltip: $"{p.Name} is ready. Click and they join your squad"))
                    Jailers.Approve(p.Who, true);
            }
            else if (asks && c.StanceToggle("join" + i, new UiRect(at, y, joinW, rowH), "Auto join", p.Approved,
                tooltip: p.Approved ? "They join by themselves as soon as they're ready. Click to be asked first"
                    : "You're told when they're ready, and you decide. Click to let them join by themselves"))
                Jailers.Approve(p.Who, !p.Approved);
            at -= winW + 10 * s;
            if (Look.Option(c, "jwin" + i, new UiRect(at, y, winW, rowH), "Win over", p.Mode == Jailers.WinOver, "Win over just this prisoner") && p.Mode != Jailers.WinOver)
                Jailers.SetMode(p.Who, Jailers.WinOver);
            at -= breakW + g;
            if (Look.Option(c, "jbrk" + i, new UiRect(at, y, breakW, rowH), "Break", p.Mode == Jailers.Break, "Break just this prisoner") && p.Mode != Jailers.Break)
                Jailers.SetMode(p.Who, Jailers.Break);

            c.Text(Look.Fit(c, p.Name, at - left - 6 * s, 12), left, y + 5 * s, 12, t.Main);
            string when = ready ? "ready to join" : p.HoursLeft < 0 ? "getting no closer" : p.HoursLeft < 1 ? "under an hour left"
                : p.HoursLeft < 48 ? $"about {p.HoursLeft:0} h left" : $"about {p.HoursLeft / 24:0} days left";
            c.Text($"{(p.Out ? "Passed out.  " : "")}Hunger {p.Hunger * 100:0}   Loyalty {p.Loyalty:0}%   Despair {p.Despair:0}%   {when}", left, y + rowH + 3 * s, 11, t.GreyedBright);
        }

        if (Shows(head)) c.Text(view.People.Any(p => Jailers.Has(p.Id)) ? "Who looks after them" : "Who looks after them: whoever is least busy", left, y + 2 * s, 11, t.BrassLight, true);
        y += head;
        for (int i = 0; i < view.People.Count; i++, y += rowH + gap)
        {
            if (!Shows(rowH)) continue;
            var p = view.People[i];
            bool on = Jailers.Has(p.Id);
            var row = new UiRect(left, y, right - left, rowH);
            bool flip = Look.TickRow(c, "jail" + i, row, "Jailer", on, tooltip: on ? "Click to take the job away" : "Click to make them a jailer. They keep their other work and see to prisoners first");
            c.Text(Look.Fit(c, p.Name, right - left - 110 * s, 12), left + 9 * s, y + 6 * s, 12, on ? t.PaperLight : t.Main);
            if (flip) Jailers.Set(p.Character, !on);
        }
        c.EndScrollWell();
        Look.ScrollBar(c, well, content, offset);
    }

    static void People(IMeitouCanvas c, WorkUi ui, WorkView view, UiRect r, UiTokens t)
    {
        float s = c.Scale, headH = 20 * s;
        Look.Heading(c, "People, and what they do now", r.X, r.Y);
        // A line for each squad with its people under it, when there's more than one
        if (!ReferenceEquals(view, _linesFor))
        {
            _linesFor = view;
            _lines.Clear();
            bool several = view.People.Select(p => p.SquadId).Distinct().Skip(1).Any();
            foreach (var squad in view.People.GroupBy(p => p.SquadId))
            {
                if (several) _lines.Add((null, [.. squad]));
                foreach (var p in squad) _lines.Add((p, []));
            }
        }
        Look.List(c, "people", new UiRect(r.X, r.Y + headH, r.Width, r.Height - headH), _lines.Count, 26 * s, (i, row) =>
        {
            float ty = row.Y + (row.Height - 13 * s) / 2, room = row.Width - 116 * s, doing = row.X + room * 0.45f;
            if (_lines[i].Person is not { } p)
            {
                var squad = _lines[i].Squad;
                int on = squad.Count(m => m.Managed);
                // Sits lower in its line, closer to its own people than to the squad above, with a thin line in between
                float top = row.Y + 6 * s, high = row.Height - 6 * s;
                if (i > 0) c.Rule(row.X, row.Y, row.Width, soft: true);
                ty = top + (high - 13 * s) / 2;
                c.Text(Look.Fit(c, squad[0].Squad, doing - row.X - 14 * s, 12), row.X + 9 * s, ty, 12, t.BrassLight, true);
                c.Text($"{on} of {squad.Count} managed", doing, ty, 11, t.GreyedBright);
                bool all = on == squad.Count;
                if (c.Button("squad" + squad[0].SquadId, new UiRect(row.X + row.Width - 112 * s, top, 112 * s, high), all ? "Manage none" : "Manage all",
                    tooltip: all ? "Give everyone in this squad their own jobs back" : "Let the work manager give everyone in this squad jobs"))
                    foreach (var m in squad.Where(m => m.Managed == all)) ui.Manage(m.Id.ToString(CultureInfo.InvariantCulture));
                return;
            }
            if (Look.TickRow(c, "man" + p.Id, row, "Managed", p.Managed,
                tooltip: (_lines[0].Person is null ? p.Squad + ". " : "") + (p.Managed ? "Click to give this person their own jobs back" : "Click to let the work manager give this person jobs")))
                ui.Manage(p.Id.ToString(CultureInfo.InvariantCulture));
            c.Text(Look.Fit(c, p.Name, doing - row.X - 14 * s, 12), row.X + 9 * s, ty, 12, p.Managed ? t.PaperLight : t.Main);
            c.Text(Look.Fit(c, Jailers.Has(p.Id) ? "Jailer, " + p.Doing : p.Doing, room * 0.55f, 12), doing, ty, 12, t.GreyedBright);
        });
    }

    static WorkView? _linesFor;
    static readonly List<(PersonView? Person, List<PersonView> Squad)> _lines = [];

    static void Stepper(IMeitouCanvas c, string id, string label, string value, UiRect r, Action down, Action up, UiTokens t)
    {
        float s = c.Scale, b = r.Height, valueW = 70 * s;
        c.Text(label, r.X, r.Y + 4 * s, 12, t.Main);
        float right = r.X + r.Width;
        if (c.Button(id + "+", new UiRect(right - b, r.Y, b, b), "+", tooltip: "More")) up();
        c.Text(value, right - b - valueW + (valueW - Look.Measure(c, value, 12)) / 2, r.Y + 4 * s, 12, t.BrassLight);
        if (c.Button(id + "-", new UiRect(right - 2 * b - valueW, r.Y, b, b), "-", tooltip: "Less")) down();
    }

    static string RuleButton(StationRule rule) => rule switch
    {
        StationRule.Best => "Best skill",
        StationRule.Anyone => "Anyone",
        StationRule.AtLeast => "Skill at least",
        StationRule.Below => "Skill below",
        StationRule.Lowest => "Lowest skill",
        _ => "Off",
    };

    static string RuleTooltip(StationRule rule) => rule switch
    {
        StationRule.Best => "The free person with the highest skill for this station",
        StationRule.Anyone => "Whoever is good at it and isn't needed more further down",
        StationRule.AtLeast => "Only people at or above the threshold, best first",
        StationRule.Below => "Only people under the threshold, best first (trainees, dummies)",
        StationRule.Lowest => "The free person with the lowest skill (to train them up)",
        _ => "Nobody is sent here",
    };
}
