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

    // ModInterface.OpenWindow("work") looks the panel up by this name, so the panel is registered under it
    internal static string PanelId => Id;

    static string _panelName = "";

    public static void Register(ModContext context, WorkUi ui)
    {
        _panelName = "mod:" + context.Id + ":" + Id;
        context.MeitouUi.AddPanel(_panelName, new MeitouPanelOptions("Work manager", Width, Height), (_, canvas, rect) => Draw(ui, canvas, rect));
        context.MeitouUi.AddUtilityPill("work", 10, (_, canvas, rect) =>
        {
            bool open = context.Interface.IsWindowOpen(Id);
            if (canvas.Button("work-pill", rect, "Work", selected: open, tooltip: "Work manager: rank stations and choose who works where"))
                ui.Toggle();
        });
    }

    static void Draw(WorkUi ui, IMeitouCanvas c, UiRect r)
    {
        var view = WorkSystem.Published;
        float s = c.Scale, pad = 10 * s, gap = 8 * s;
        var t = c.Tokens;

        // Toolbar: four switches
        float barH = 28 * s, bw = (r.Width - 2 * pad - 4 * gap) / 5, x = r.X + pad, y = r.Y + pad * 0.5f;
        Switch(c, ui, "plan", view.AutoPlan ? "Auto plan: on" : "Auto plan: off", view.AutoPlan, new UiRect(x, y, bw, barH),
            "On: the work manager orders the stations and sets their rules and workers itself, from your stations and people. "
            + "Moving a station or changing its rule turns this off");
        Switch(c, ui, "supply", view.Supply ? "Keep topped up: on" : "Keep topped up: off", view.Supply, new UiRect(x + (bw + gap), y, bw, barH),
            "On: a farm out of water or a machine with an empty input that nobody works gets someone to fill it first, before they go back "
            + "to their own work");
        x += bw + gap;
        Switch(c, ui, "enabled", view.Enabled ? "Managing: on" : "Managing: off", view.Enabled, new UiRect(x + (bw + gap), y, bw, barH),
            "Off: the work manager leaves everyone's jobs alone");
        Switch(c, ui, "train", view.AutoTrain ? "Auto-train: on" : "Auto-train: off", view.AutoTrain, new UiRect(x + 2 * (bw + gap), y, bw, barH),
            "People with nothing to do train on your dummies until they reach each dummy's cap");
        Switch(c, ui, "xp", view.WeaponXp ? "Weapon XP: on" : "Weapon XP: off", view.WeaponXp, new UiRect(x + 3 * (bw + gap), y, bw, barH),
            "At a melee attack dummy, the weapon you hold also gains skill, up to the dummy's cap");

        float top = Priorities(c, ui, view, r.X + pad, y + barH + gap, r.Width - 2 * pad), bottom = r.Y + r.Height - pad;
        float leftW = (r.Width - 2 * pad - gap) * 0.52f, rightX = r.X + pad + leftW + gap, rightW = r.X + r.Width - pad - rightX;
        Stations(c, ui, view, new UiRect(r.X + pad, top, leftW, bottom - top), t);

        float detailH = (bottom - top) * 0.55f;
        Detail(c, ui, view, new UiRect(rightX, top, rightW, detailH), t);
        People(c, ui, view, new UiRect(rightX, top + detailH + gap, rightW, bottom - top - detailH - gap), t);
    }

    // Two rows under the toolbar: focus presets, then the categories in priority order (click one to move it up). Returns the y below them
    static Category? _picked;   // the category picked up to move, if any

    static float Priorities(IMeitouCanvas c, WorkUi ui, WorkView view, float x, float y, float width)
    {
        float s = c.Scale, h = 26 * s, gap = 6 * s, labelW = 70 * s;
        var t = c.Tokens;
        string auto = view.AutoPlan ? "" : ". Turns the auto plan on";

        c.Text("Focus", x, y + 6 * s, 12, t.BrassLight, true);
        float pw = (width - labelW - (Categories.Presets.Length - 1) * gap) / Categories.Presets.Length;
        for (int i = 0; i < Categories.Presets.Length; i++)
        {
            var (name, tooltip, order) = Categories.Presets[i];
            bool current = view.Categories.SequenceEqual(order);
            if (c.Button("preset" + i, new UiRect(x + labelW + i * (pw + gap), y, pw, h), name, selected: current, tooltip: tooltip + auto))
                ui.SetCategories(order);
        }
        y += h + gap;

        // Click a category to pick it up, then click where it should go (the canvas has no drag and drop for mods)
        c.Text("Priority", x, y + 6 * s, 12, t.BrassLight, true);
        int n = view.Categories.Count;
        float cw = (width - labelW - (n - 1) * gap) / n;
        if (_picked is { } p && !view.Categories.Contains(p)) _picked = null;
        for (int i = 0; i < n; i++)
        {
            var category = view.Categories[i];
            string tip = _picked is null ? $"{Categories.Describe(category)}. Click to pick it up, then click where it should go"
                : _picked == category ? "Click again to put it back"
                : $"Move {Categories.Label(_picked.Value).ToLowerInvariant()} here";
            if (c.Button("cat" + category, new UiRect(x + labelW + i * (cw + gap), y, cw, h), Categories.Label(category),
                selected: _picked == category, tooltip: tip + auto))
            {
                if (_picked is not { } picked) _picked = category;
                else
                {
                    if (picked != category) ui.MoveCategory(picked, i);
                    _picked = null;
                }
            }
        }
        c.Text(_picked is null ? "high  >  low" : "now click where it goes", x + labelW, y + h + 2 * s, 10, t.GreyedBright, false);
        y += 14 * s;
        return y + h + gap;
    }

    static void Switch(IMeitouCanvas c, WorkUi ui, string flag, string label, bool on, UiRect rect, string tooltip)
    {
        // The game's own on/off switch (the stance toggles' look), so on and off read at a glance
        if (c.StanceToggle("flag-" + flag, rect, label, on, tooltip: tooltip)) ui.ToggleFlag(flag);
    }

    // The scroll well already takes the wheel and a drag on its right edge, but draws no bar. This draws one where the game takes the drag
    // (the same sizes as the game's own scroll: 4 px above and below, a thumb of at least 20)
    static void ScrollBar(IMeitouCanvas c, UiRect well, float content, float offset)
    {
        float most = content - well.Height;
        if (most <= 1) return;
        float s = c.Scale, track = MathF.Max(16, well.Height - 8), thumb = Math.Clamp(track * well.Height / content, MathF.Min(track, 20), track);
        float x = well.X + well.Width - 9 * s;
        c.Well(new UiRect(x, well.Y + 4, 6 * s, track), 3 * s);
        c.PaperCard(new UiRect(x, well.Y + 4 + offset / most * (track - thumb), 6 * s, thumb), 3 * s);
    }

    const string JailersRow = "#jailers";   // the selected row when it's the jailers, not a station

    static void Stations(IMeitouCanvas c, WorkUi ui, WorkView view, UiRect r, UiTokens t)
    {
        float s = c.Scale, headH = 20 * s, rowH = 26 * s, gap = 4 * s;
        c.Text(view.AutoPlan ? "Stations, highest priority first (auto plan)" : "Stations, highest priority first", r.X, r.Y, 12, t.BrassLight, true);
        var well = new UiRect(r.X, r.Y + headH, r.Width, r.Height - headH);
        int jailerRows = Jailers.Available ? 1 : 0;
        float content = (view.Stations.Count + jailerRows) * (rowH + gap) + gap;
        float offset = c.BeginScrollWell("stations", well, content);

        string? chosen = ui.Selected ?? view.Stations.FirstOrDefault()?.Site;
        float y = well.Y + gap - offset, x = well.X + 6 * s, w = well.Width - 12 * s - 10 * s;
        if (jailerRows > 0)
        {
            if (y >= well.Y && y + rowH <= well.Y + well.Height)
            {
                bool on = chosen == JailersRow;
                var row = new UiRect(x, y, w, rowH);
                if (c.Button("jailers", row, "", selected: on, tooltip: "Who looks after your prisoners, and how (from the Recruit mod)")) ui.Selected = JailersRow;
                c.Text("Jailers", row.X + 8 * s, row.Y + 6 * s, 12, on ? t.SelectedInk : t.Main);
                int count = view.People.Count(p => Jailers.Has(p.Id));
                string right = Jailers.Mode switch { Jailers.Break => "Break", Jailers.WinOver => "Win over", _ => "off" };
                if (Jailers.Mode != Jailers.Off) right += count == 0 ? "  auto" : $"  {count}";
                c.Text(right, row.X + row.Width - Measure(right, s) - 8 * s, row.Y + 6 * s, 11, on ? t.SelectedInk : t.GreyedBright);
            }
            y += rowH + gap;
        }
        if (view.Stations.Count == 0) c.Text("No finished stations yet. Build a bench, farm or training dummy.", x, y + 4 * s, 12, t.Main);
        string auto = view.AutoPlan ? " (turns the auto plan off)" : "";
        for (int i = 0; i < view.Stations.Count; i++, y += rowH + gap)
        {
            if (y < well.Y || y + rowH > well.Y + well.Height) continue;   // the game's buttons ignore the well's clip, so only whole rows
            var st = view.Stations[i];
            float sb = rowH;
            if (c.Button("up" + i, new UiRect(x, y, sb, rowH), "^", tooltip: "Higher priority" + auto)) ui.Move(st.Site, -1);
            if (c.Button("dn" + i, new UiRect(x + sb + 3 * s, y, sb, rowH), "v", tooltip: "Lower priority" + auto)) ui.Move(st.Site, +1);

            var row = new UiRect(x + 2 * (sb + 3 * s), y, w - 2 * (sb + 3 * s), rowH);
            bool isChosen = st.Site == chosen;
            int want = Math.Min(st.Workers, st.MaxWorkers);
            string fill = st.Rule == StationRule.Off ? "off" : $"{st.Assigned.Count}/{want}";
            if (c.Button("pick" + i, row, "", selected: isChosen,
                tooltip: $"{st.Name}: uses {st.Skill}" + (st.Dummy ? $", trains up to {st.Cap}" : "")))
                ui.Selected = st.Site;
            var ink = isChosen ? t.SelectedInk : t.Main;
            c.Text($"{i + 1}. {st.Name}", row.X + 8 * s, row.Y + 6 * s, 12, ink);
            string right = $"{Rules.Label(st.Rule, st.Threshold)}  {fill}";
            c.Text(right, row.X + row.Width - Measure(right, s) - 8 * s, row.Y + 6 * s, 11, isChosen ? ink : t.GreyedBright);
        }
        c.EndScrollWell();
        ScrollBar(c, well, content, offset);
    }

    static void Detail(IMeitouCanvas c, WorkUi ui, WorkView view, UiRect r, UiTokens t)
    {
        float s = c.Scale, pad = 10 * s, line = 22 * s;
        if (ui.Selected == JailersRow && Jailers.Available)
        {
            JailerDetail(c, view, r, t);
            return;
        }
        c.Well(r);
        var st = view.Stations.FirstOrDefault(x => x.Site == ui.Selected) ?? view.Stations.FirstOrDefault();
        if (st is null) return;
        ui.Selected ??= st.Site;

        float x = r.X + pad, w = r.Width - 2 * pad, y = r.Y + pad;
        c.Text(st.Name, x, y, 15, t.BrassLight);
        y += 24 * s;
        c.Text(st.Dummy ? $"Trains {st.Skill.ToLowerInvariant()} up to {st.Cap}" : $"Uses {st.Skill.ToLowerInvariant()}", x, y, 12, t.GreyedBright);
        y += 22 * s;
        c.Text("Who works here", x, y, 11, t.BrassLight, true);
        y += 18 * s;

        float bw = (w - 2 * 4 * s) / 3, bh = 26 * s;
        for (int i = 0; i < Rules.All.Length; i++)
        {
            var rule = Rules.All[i];
            var rect = new UiRect(x + i % 3 * (bw + 4 * s), y + i / 3 * (bh + 4 * s), bw, bh);
            if (c.Button("rule" + rule, rect, RuleButton(rule), selected: rule == st.Rule,
                tooltip: RuleTooltip(rule) + (view.AutoPlan ? ". Changing it turns the auto plan off" : "")))
                ui.SetRule(v => v with { Rule = rule });
        }
        y += 2 * (bh + 4 * s) + 4 * s;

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
            y += line + 6 * s;
        }

        c.Text("Assigned now", x, y, 11, t.BrassLight, true);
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

    static readonly (int Mode, string Name, string Text, string Tooltip)[] JailerModes =
    [
        (Jailers.Break, "Break", "Kept hungry, but alive, until they give in.",
            "Just enough food to stay alive, so their despair grows. Wounds still get treated"),
        (Jailers.WinOver, "Win over", "Fed the best food you have. Better food, more loyalty.",
            "Hungry prisoners get the best food in storage and wounds get treated, so their loyalty grows"),
        (Jailers.Off, "Off", "Jailers leave your prisoners alone. They can starve.", "Nobody feeds, treats or recruits prisoners"),
    ];

    // How prisoners are handled, then who does it; the changes go to the Recruit mod
    static void JailerDetail(IMeitouCanvas c, WorkView view, UiRect r, UiTokens t)
    {
        float s = c.Scale, pad = 10 * s, rowH = 24 * s, gap = 3 * s, x = r.X + pad, w = r.Width - 2 * pad, y = r.Y + pad;
        c.Text("Jailers", x, y, 15, t.BrassLight);
        y += 24 * s;
        c.Text("Your prisoners", x, y, 11, t.BrassLight, true);
        y += 18 * s;
        int mode = Jailers.Mode;
        float mw = (w - 2 * 4 * s) / 3;
        for (int i = 0; i < JailerModes.Length; i++)
        {
            var (value, name, _, tooltip) = JailerModes[i];
            if (c.Button("jailmode" + i, new UiRect(x + i * (mw + 4 * s), y, mw, 26 * s), name, selected: value == mode, tooltip: tooltip) && value != mode)
                Jailers.SetMode(value);
        }
        y += 32 * s;
        c.Text(JailerModes.First(m => m.Mode == mode).Text, x, y, 12, t.GreyedBright);
        y += 22 * s;
        c.Text(view.People.Any(p => Jailers.Has(p.Id)) ? "Who does it" : "Who does it: whoever is closest", x, y, 11, t.BrassLight, true);
        y += 18 * s;

        var well = new UiRect(r.X, y, r.Width, r.Y + r.Height - y);
        float content = view.People.Count * (rowH + gap) + gap, offset = c.BeginScrollWell("jailer-people", well, content);
        float bw = 86 * s, right = well.X + well.Width - 18 * s;
        y = well.Y + gap - offset;
        for (int i = 0; i < view.People.Count; i++, y += rowH + gap)
        {
            if (y < well.Y || y + rowH > well.Y + well.Height) continue;   // the game's buttons ignore the well's clip, so only whole rows
            var p = view.People[i];
            bool on = Jailers.Has(p.Id);
            c.Text(p.Name, well.X + 8 * s, y + 5 * s, 12, t.Main);
            if (c.StanceToggle("jail" + i, new UiRect(right - bw, y, bw, rowH), on ? "Jailer" : "Off", on,
                tooltip: on ? "Click to take the job away" : "Click to make them a jailer. They keep their other work and see to prisoners first"))
                Jailers.Set(p.Character, !on);
        }
        c.EndScrollWell();
        ScrollBar(c, well, content, offset);
    }

    static void People(IMeitouCanvas c, WorkUi ui, WorkView view, UiRect r, UiTokens t)
    {
        float s = c.Scale, headH = 20 * s, rowH = 24 * s, gap = 3 * s;
        c.Text("People", r.X, r.Y, 12, t.BrassLight, true);
        var well = new UiRect(r.X, r.Y + headH, r.Width, r.Height - headH);
        float content = view.People.Count * (rowH + gap) + gap, offset = c.BeginScrollWell("people", well, content);
        float x = well.X + 8 * s, w = well.Width - 16 * s - 10 * s, y = well.Y + gap - offset, bw = 86 * s;
        for (int i = 0; i < view.People.Count; i++, y += rowH + gap)
        {
            if (y < well.Y || y + rowH > well.Y + well.Height) continue;   // the game's buttons ignore the well's clip, so only whole rows
            var p = view.People[i];
            c.Text(p.Name, x, y + 5 * s, 12, t.Main);
            c.Text(Jailers.Has(p.Id) ? p.Doing + ", jailer" : p.Doing, x + (w - bw) * 0.45f, y + 5 * s, 12, t.GreyedBright);
            if (c.StanceToggle("man" + i, new UiRect(x + w - bw, y, bw, rowH), p.Managed ? "Managed" : "Off", p.Managed,
                tooltip: p.Managed ? "Click to leave this person's jobs alone" : "Click to let the work manager give this person jobs"))
                ui.Manage(p.Id.ToString(CultureInfo.InvariantCulture));
        }
        c.EndScrollWell();
        ScrollBar(c, well, content, offset);
    }

    static void Stepper(IMeitouCanvas c, string id, string label, string value, UiRect r, Action down, Action up, UiTokens t)
    {
        float s = c.Scale, b = r.Height, valueW = 70 * s;
        c.Text(label, r.X, r.Y + 4 * s, 12, t.Main);
        float right = r.X + r.Width;
        if (c.Button(id + "+", new UiRect(right - b, r.Y, b, b), "+", tooltip: "More")) up();
        c.Text(value, right - b - valueW + (valueW - Measure(value, s)) / 2, r.Y + 4 * s, 12, t.BrassLight);
        if (c.Button(id + "-", new UiRect(right - 2 * b - valueW, r.Y, b, b), "-", tooltip: "Less")) down();
    }

    // A rough text width for right-aligning (the canvas gives no measure); 12 px text is about 6.2 px a character
    static float Measure(string text, float scale) => text.Length * 6.2f * scale;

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
        StationRule.Anyone => "Whoever the skilled stations further down need least",
        StationRule.AtLeast => "Only people at or above the threshold, best first",
        StationRule.Below => "Only people under the threshold, best first (trainees, dummies)",
        StationRule.Lowest => "The free person with the lowest skill (to train them up)",
        _ => "Nobody is sent here",
    };
}
