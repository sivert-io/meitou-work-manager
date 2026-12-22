using System.Globalization;
using System.Numerics;
using Meitou.Data.Ui;
using Meitou.Game.Ui;
using Meitou.Modding;

namespace WorkManager;

// The work manager window, drawn with the game's own window, button and panel skins: stations by priority on the left (move them with the
// arrows, click one to edit it), the chosen station's rule, threshold and worker count with who it has now on the right, and everyone's
// current work with a managed switch below. The character panel gets a "Work" line and a button that opens the window. Built every frame from
// what the simulation last published; every change goes back as a WorkEdit command, so it saves with the game and applies while paused
sealed class WorkUi(ModContext context) : IUiExtension
{
    // Sizes follow the game's own window template (Kenshi_WindowCX): a 38 pixel header strip over the window body
    const float Width = 880, Height = 600, HeaderH = 38, Pad = 12, Gap = 8, RowH = 28, ToolH = 34, LeftW = 450, Inset = 6;

    // The game's skins (data/gui/skins/kenshi_skins.xml) and fonts, so the window looks like the game's own windows
    const string WindowSkin = "Kenshi_GenericWindowSkin", HeaderSkin = "Kenshi_GenericWindowHeaderSkin", CloseSkin = "Kenshi_CloseButtonSkin",
        ButtonSkin = "Kenshi_Button1Skin", InsetSkin = "Kenshi_GenericTextBoxSkin", Painted = "Kenshi_PaintedTextFont_Medium",
        Standard = "Kenshi_StandardFont_Medium";

    // A chosen button is the game's button tinted warm, as the game's lit tabs read
    static readonly Vector4 ChosenTint = new(1f, 0.78f, 0.42f, 1);

    bool _open;
    internal string? Selected { get => _selected; set => _selected = value; }
    string? _selected;

    string _window = "", _header = "", _inset = "", _row = "", _rowChosen = "", _button = "", _small = "", _close = "", _label = "", _muted = "",
        _title = "", _heading = "", _caption = "";
    string _closeAction = "", _flag = "", _select = "", _up = "", _down = "", _rule = "", _thrDown = "", _thrUp = "", _wrkDown = "", _wrkUp = "",
        _manage = "";

    public string Id => "workmanager";

    // Opens the native Meitou window when the Meitou HUD has it, else this skinned window (the classic HUD)
    public void Toggle()
    {
        if (context.Interface.IsWindowOpen(MeitouWindow.PanelId)) context.Interface.CloseWindow(MeitouWindow.PanelId);
        else if (!context.Interface.OpenWindow(MeitouWindow.PanelId)) _open = !_open;
    }

    public void Register(UiRegistration registration)
    {
        var text = new Vector4(0.93f, 0.91f, 0.86f, 1);
        var muted = new Vector4(0.66f, 0.63f, 0.57f, 1);
        var gold = new Vector4(0.95f, 0.80f, 0.45f, 1);
        _window = registration.RegisterStyle("window", new UiStyle { Skin = WindowSkin });
        _header = registration.RegisterStyle("header", new UiStyle { Skin = HeaderSkin });
        _inset = registration.RegisterStyle("inset", new UiStyle { Skin = InsetSkin });
        _caption = registration.RegisterStyle("caption", new UiStyle
        {
            FontName = Painted, Text = new Vector4(0.86f, 0.82f, 0.74f, 1), TextAlign = "Center", TextScale = 1.1f,
        });
        _row = registration.RegisterStyle("row", new UiStyle
        {
            Hover = new Vector4(1, 1, 1, 0.06f), Active = new Vector4(1, 1, 1, 0.10f), Text = text, FontName = Standard,
            TextPadding = new UiInsets(8, 0, 8, 0),
        });
        _rowChosen = registration.RegisterStyle("rowchosen", new UiStyle
        {
            Background = new Vector4(0.80f, 0.60f, 0.25f, 0.22f), Hover = new Vector4(0.80f, 0.60f, 0.25f, 0.30f), Text = gold, FontName = Standard,
            TextPadding = new UiInsets(8, 0, 8, 0),
        });
        _button = registration.RegisterStyle("button", new UiStyle
        {
            Skin = ButtonSkin, FontName = Painted, Text = text, TextAlign = "Center",
        });
        _small = registration.RegisterStyle("small", new UiStyle
        {
            Skin = ButtonSkin, FontName = Standard, Text = text, TextAlign = "Center",
        });
        _close = registration.RegisterStyle("close", new UiStyle { Skin = CloseSkin });
        _label = registration.RegisterStyle("label", new UiStyle { Text = text, FontName = Standard });
        _muted = registration.RegisterStyle("muted", new UiStyle { Text = muted, FontName = Standard });
        _heading = registration.RegisterStyle("heading", new UiStyle { Text = muted, FontName = Painted, TextScale = 0.9f });
        _title = registration.RegisterStyle("title", new UiStyle { Text = gold, FontName = Painted, TextScale = 1.15f });

        _closeAction = registration.RegisterAction("close", _ => _open = false);
        _flag = registration.RegisterAction("flag", a => ToggleFlag(a.Argument));
        _select = registration.RegisterAction("select", a => _selected = a.Argument);
        _up = registration.RegisterAction("up", a => Move(a.Argument, -1));
        _down = registration.RegisterAction("down", a => Move(a.Argument, +1));
        _rule = registration.RegisterAction("rule", a => SetRule(r => r with { Rule = Enum.Parse<StationRule>(a.Argument) }));
        _thrDown = registration.RegisterAction("thrdown", _ => SetRule(r => r with { Threshold = Math.Max(0, r.Threshold - 5) }));
        _thrUp = registration.RegisterAction("thrup", _ => SetRule(r => r with { Threshold = Math.Min(100, r.Threshold + 5) }));
        _wrkDown = registration.RegisterAction("wrkdown", _ => SetRule(r => r with { Workers = Math.Max(0, r.Workers - 1) }));
        _wrkUp = registration.RegisterAction("wrkup", _ => SetRule(r => r with { Workers = Math.Min(r.MaxWorkers, r.Workers + 1) }));
        _manage = registration.RegisterAction("manage", a => Manage(a.Argument));

        // Under the character's stats: what the work manager has them doing, and a button that opens the window. The jobs list is left as it is
        registration.AddCharacterPanelLines(PanelLines);
        registration.Contribute(UiSlots.Overlay, Build);
    }

    IEnumerable<UiCharacterLine> PanelLines(UiCharacterContext character)
    {
        if (WorkSystem.Published.People.FirstOrDefault(p => p.Character == character.Id) is not { } person) return [];
        return
        [
            new UiCharacterLine("Work", person.Doing, Tooltip: person.Managed
                ? "Chosen by the work manager. Their other jobs stay on their list"
                : "The work manager leaves this person's jobs alone"),
        ];
    }

    internal void Send(EditKind kind, string site = "", int a = 0, int b = 0, int c = 0, ulong person = 0) =>
        context.Enqueue(new WorkEdit(kind, site, a, b, c, person) { Tick = context.Tick });

    // The priority categories: a new order (a preset), or one category moved a place up
    internal void SetCategories(IReadOnlyList<Category> order) => Send(EditKind.SetCategories, a: Categories.Pack(order));

    internal void MoveCategory(Category category, int to)
    {
        var order = WorkSystem.Published.Categories.ToList();
        if (!order.Remove(category)) return;
        order.Insert(Math.Clamp(to, 0, order.Count), category);
        SetCategories(order);
    }

    internal void RaiseCategory(Category category)
    {
        var order = WorkSystem.Published.Categories.ToList();
        int at = order.IndexOf(category);
        if (at <= 0) return;
        (order[at - 1], order[at]) = (order[at], order[at - 1]);
        SetCategories(order);
    }

    internal void ToggleFlag(string which)
    {
        var v = WorkSystem.Published;
        bool enabled = v.Enabled ^ (which == "enabled"), train = v.AutoTrain ^ (which == "train"), xp = v.WeaponXp ^ (which == "xp"),
            plan = v.AutoPlan ^ (which == "plan"), supply = v.Supply ^ (which == "supply"), roles = v.Roles ^ (which == "roles");
        Send(EditKind.SetFlags, a: (enabled ? 1 : 0) | (train ? 2 : 0) | (xp ? 4 : 0) | (plan ? 8 : 0) | (supply ? 16 : 0) | (roles ? 32 : 0));
    }

    internal void Move(string site, int by)
    {
        int index = WorkSystem.Published.Stations.ToList().FindIndex(s => s.Site == site);
        if (index >= 0) Send(EditKind.Move, site, Math.Max(0, index + by));
        _selected = site;
    }

    internal void SetRule(Func<StationView, StationView> change)
    {
        if (WorkSystem.Published.Stations.FirstOrDefault(s => s.Site == _selected) is not { } station) return;
        var next = change(station);
        Send(EditKind.SetRule, station.Site, (int)next.Rule, next.Threshold, next.Workers);
    }

    internal void Manage(string argument)
    {
        ulong id = ulong.Parse(argument, CultureInfo.InvariantCulture);
        bool managed = WorkSystem.Published.People.FirstOrDefault(p => p.Id == id)?.Managed ?? true;
        Send(EditKind.SetManaged, a: managed ? 0 : 1, person: id);
    }

    UiNode Build(UiFrameContext frame)
    {
        if (!_open) return new UiNode("wm") { Visible = false, Layer = UiOverlayLayer.Popup };

        var view = WorkSystem.Published;
        var vp = frame.Viewport;
        float w = MathF.Min(Width, vp.Width - 20), h = MathF.Min(Height, vp.Height - 20);
        var root = new UiNode("wm")
        {
            Placement = new UiPlacement(w, h, vp.X + (vp.Width - w) / 2, vp.Y + (vp.Height - h) / 2),
            Flow = UiFlow.Column, Layer = UiOverlayLayer.Popup,
        };

        var header = new UiNode("header") { Placement = new UiPlacement(w, HeaderH), Style = _header, Flow = UiFlow.Row };
        header.Children.Add(new UiNode("caption", UiNodeKind.Label)
        {
            Placement = new UiPlacement(w - 40, HeaderH), Text = "Work manager", Style = _caption,
        });
        header.Children.Add(new UiNode("closebox") { Placement = new UiPlacement(40, HeaderH), Padding = 3, Flow = UiFlow.Row });
        header.Children[^1].Children.Add(new UiNode("close", UiNodeKind.Button)
        {
            Placement = new UiPlacement(31, 32), Style = _close, Action = _closeAction, Tooltip = "Close",
        });
        root.Children.Add(header);

        var window = new UiNode("window")
        {
            Placement = new UiPlacement(w, h - HeaderH), Style = _window, Flow = UiFlow.Column, Padding = Pad, Gap = Gap,
        };
        float inner = w - 2 * Pad;
        window.Children.Add(Toolbar(view, inner));

        float bodyH = h - HeaderH - 2 * Pad - ToolH - Gap;
        var body = new UiNode("body") { Placement = new UiPlacement(inner, bodyH), Flow = UiFlow.Row, Gap = Gap * 1.5f };
        float leftW = MathF.Min(LeftW, inner * 0.55f), rightW = inner - leftW - Gap * 1.5f;
        body.Children.Add(StationList(view, leftW, bodyH));
        body.Children.Add(RightColumn(view, rightW, bodyH));
        window.Children.Add(body);
        root.Children.Add(window);
        return root;
    }

    UiNode Toolbar(WorkView view, float width)
    {
        var bar = new UiNode("toolbar") { Placement = new UiPlacement(width, ToolH), Flow = UiFlow.Row, Gap = Gap };
        float bw = (width - 5 * Gap) / 6;
        bar.Children.Add(Toggle("plan", view.AutoPlan ? "Auto plan: on" : "Auto plan: off", view.AutoPlan, bw,
            "On: the work manager orders the stations and sets their rules and workers itself, from your stations and people. "
            + "Moving a station or changing its rule turns this off"));
        bar.Children.Add(Toggle("supply", view.Supply ? "Topped up: on" : "Topped up: off", view.Supply, bw,
            "On: a farm out of water or a machine with an empty input that nobody works gets someone to fill it first"));
        bar.Children.Add(Toggle("enabled", view.Enabled ? "Managing: on" : "Managing: off", view.Enabled, bw,
            "Off: the work manager leaves everyone's jobs alone"));
        bar.Children.Add(Toggle("train", view.AutoTrain ? "Auto-train: on" : "Auto-train: off", view.AutoTrain, bw,
            "People with nothing to do train on your dummies until they reach each dummy's cap"));
        bar.Children.Add(Toggle("xp", view.WeaponXp ? "Weapon XP: on" : "Weapon XP: off", view.WeaponXp, bw,
            "At a melee attack dummy, the weapon you hold also gains skill, up to the dummy's cap"));
        bar.Children.Add(Toggle("roles", view.Roles ? "Medic, hauler: on" : "Medic, hauler: off", view.Roles, bw,
            "Your best medic also treats and rescues people, and in a base of six or more one person hauls to storage"));
        return bar;
    }

    UiNode Toggle(string flag, string text, bool on, float width, string tooltip) => new("flag" + flag, UiNodeKind.Button)
    {
        Placement = new UiPlacement(width, ToolH), Style = _button, Text = text, Action = _flag, Argument = flag, Tooltip = tooltip,
        Tint = on ? ChosenTint : null,
    };

    UiNode StationList(WorkView view, float width, float height)
    {
        var column = new UiNode("left") { Placement = new UiPlacement(width, height), Flow = UiFlow.Column, Gap = 4 };
        column.Children.Add(Label("lefttitle", view.AutoPlan ? "Stations, highest priority first (auto plan)" : "Stations, highest priority first",
            width, 22, _heading));

        var panel = new UiNode("stationsbox") { Placement = new UiPlacement(width, height - 26), Style = _inset, Padding = Inset };
        var scroll = new UiNode("stations", UiNodeKind.ScrollView)
        {
            Placement = new UiPlacement(width - 2 * Inset, height - 26 - 2 * Inset), Flow = UiFlow.Column, Gap = 3,
        };
        if (view.Stations.Count == 0)
        {
            scroll.Children.Add(Label("none", "No finished stations yet. Build a bench, farm or training dummy.", width - 20, RowH, _muted));
        }

        float rowW = width - 2 * Inset - 18;
        for (int i = 0; i < view.Stations.Count; i++)
        {
            var s = view.Stations[i];
            bool chosen = s.Site == (_selected ?? view.Stations[0].Site);
            var row = new UiNode("st" + i) { Placement = new UiPlacement(rowW, RowH), Flow = UiFlow.Row, Gap = 3 };
            row.Children.Add(SmallButton("up" + i, "^", _up, s.Site, view.AutoPlan ? "Higher priority (turns the auto plan off)" : "Higher priority"));
            row.Children.Add(SmallButton("dn" + i, "v", _down, s.Site, view.AutoPlan ? "Lower priority (turns the auto plan off)" : "Lower priority"));
            int want = Math.Min(s.Workers, s.MaxWorkers);
            string fill = s.Rule == StationRule.Off ? "off" : $"{s.Assigned.Count}/{want}";
            row.Children.Add(new UiNode("pick" + i, UiNodeKind.Button)
            {
                Placement = new UiPlacement(rowW - 2 * (RowH + 3), RowH), Style = chosen ? _rowChosen : _row,
                Text = $"{i + 1}.  {s.Name}   #9a9488{Rules.Label(s.Rule, s.Threshold)}  ·  {fill}", Action = _select, Argument = s.Site,
                Tooltip = $"{s.Name}: uses {s.Skill}" + (s.Dummy ? $", trains up to {s.Cap}" : ""),
            });
            scroll.Children.Add(row);
        }
        panel.Children.Add(scroll);
        column.Children.Add(panel);
        return column;
    }

    UiNode RightColumn(WorkView view, float width, float height)
    {
        var column = new UiNode("right") { Placement = new UiPlacement(width, height), Flow = UiFlow.Column, Gap = 4 };
        float detailH = height * 0.56f;
        var detail = new UiNode("detailbox") { Placement = new UiPlacement(width, detailH), Style = _inset, Padding = Inset + 4 };
        detail.Children.Add(Detail(view, width - 2 * (Inset + 4), detailH - 2 * (Inset + 4)));
        column.Children.Add(detail);
        column.Children.Add(Label("peopletitle", "People", width, 22, _heading));
        float peopleH = height - detailH - 30;
        var people = new UiNode("peoplebox") { Placement = new UiPlacement(width, peopleH), Style = _inset, Padding = Inset };
        people.Children.Add(PeopleList(view, width - 2 * Inset, peopleH - 2 * Inset));
        column.Children.Add(people);
        return column;
    }

    UiNode Detail(WorkView view, float width, float height)
    {
        var box = new UiNode("detail") { Placement = new UiPlacement(width, height), Flow = UiFlow.Column, Gap = 5 };
        var s = view.Stations.FirstOrDefault(x => x.Site == _selected) ?? view.Stations.FirstOrDefault();
        if (s is null) return box;
        _selected ??= s.Site;

        box.Children.Add(Label("name", s.Name, width, 22, _title));
        box.Children.Add(Label("uses", s.Dummy ? $"Trains {s.Skill.ToLowerInvariant()} up to {s.Cap}" : $"Uses {s.Skill.ToLowerInvariant()}", width,
            18, _muted));
        box.Children.Add(Label("who", "Who works here", width, 20, _heading));

        float bw = (width - 2 * 4) / 3;
        for (int line = 0; line < 2; line++)
        {
            var buttons = new UiNode("rules" + line) { Placement = new UiPlacement(width, 28), Flow = UiFlow.Row, Gap = 4 };
            foreach (var rule in Rules.All.Skip(line * 3).Take(3))
            {
                buttons.Children.Add(new UiNode("rule" + rule, UiNodeKind.Button)
                {
                    Placement = new UiPlacement(bw, 28), Style = _small, Text = RuleButton(rule), Tint = rule == s.Rule ? ChosenTint : null,
                    Action = _rule, Argument = rule.ToString(), Tooltip = RuleTooltip(rule)
                        + (view.AutoPlan ? ". Changing it turns the auto plan off" : ""),
                });
            }
            box.Children.Add(buttons);
        }

        if (s.Rule is StationRule.AtLeast or StationRule.Below)
            box.Children.Add(Stepper("thr", "Skill threshold", s.Threshold.ToString(CultureInfo.InvariantCulture), _thrDown, _thrUp, width));
        if (s.Rule != StationRule.Off)
            box.Children.Add(Stepper("wrk", "Workers", $"{Math.Min(s.Workers, s.MaxWorkers)} of {s.MaxWorkers}", _wrkDown, _wrkUp, width));

        box.Children.Add(Label("assignedtitle", "Assigned now", width, 20, _heading));
        if (s.Assigned.Count == 0) box.Children.Add(Label("nobody", s.Rule == StationRule.Off ? "Nobody: this station is off" : "Nobody fits the rule",
            width, 18, _muted));
        for (int i = 0; i < Math.Min(s.Assigned.Count, 6); i++)
        {
            var (name, skill) = s.Assigned[i];
            box.Children.Add(Label("as" + i, $"{name}   #9a9488{s.Skill} {skill}", width, 18, _label));
        }
        return box;
    }

    UiNode PeopleList(WorkView view, float width, float height)
    {
        var scroll = new UiNode("people", UiNodeKind.ScrollView) { Placement = new UiPlacement(width, height), Flow = UiFlow.Column, Gap = 2 };
        float rowW = width - 18;
        for (int i = 0; i < view.People.Count; i++)
        {
            var p = view.People[i];
            var row = new UiNode("p" + i) { Placement = new UiPlacement(rowW, 24), Flow = UiFlow.Row, Gap = 4 };
            row.Children.Add(Label("pn" + i, p.Name, rowW * 0.36f, 24, _label));
            row.Children.Add(Label("pd" + i, p.Doing, rowW * 0.44f, 24, _muted));
            row.Children.Add(new UiNode("pm" + i, UiNodeKind.Button)
            {
                Placement = new UiPlacement(rowW * 0.20f - 8, 24), Style = _small, Tint = p.Managed ? ChosenTint : null,
                Text = p.Managed ? "Managed" : "Off",
                Action = _manage, Argument = p.Id.ToString(CultureInfo.InvariantCulture),
                Tooltip = p.Managed ? "Click to leave this person's jobs alone" : "Click to let the work manager give this person jobs",
            });
            scroll.Children.Add(row);
        }
        return scroll;
    }

    UiNode Stepper(string id, string label, string value, string down, string up, float width)
    {
        var row = new UiNode(id) { Placement = new UiPlacement(width, RowH), Flow = UiFlow.Row, Gap = 4 };
        row.Children.Add(Label(id + "l", label, width - 2 * RowH - 70 - 3 * 4, RowH, _label));
        row.Children.Add(SmallButton(id + "-", "-", down, "", "Less"));
        row.Children.Add(Label(id + "v", value, 70, RowH, _label));
        row.Children.Add(SmallButton(id + "+", "+", up, "", "More"));
        return row;
    }

    UiNode SmallButton(string id, string text, string action, string argument, string tooltip) => new(id, UiNodeKind.Button)
    {
        Placement = new UiPlacement(RowH, RowH), Style = _small, Text = text, Action = action, Argument = argument,
        Tooltip = tooltip,
    };

    static UiNode Label(string id, string text, float width, float height, string style) => new(id, UiNodeKind.Label)
    {
        Placement = new UiPlacement(width, height), Text = text, Style = style,
    };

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
