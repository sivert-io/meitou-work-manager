![Meitou Work Manager](images/banner.jpg)

# Meitou Work Manager

Sends everyone in your base to the job they're best at, keeps the farms harvested and the machines fed, and puts idle people on the training dummies, all from one window.

![The Work window](images/window.jpg)

| | |
|---|---|
| **Website** | [mods.sivert.io/work-manager](https://mods.sivert.io/work-manager) |
| **Tested on** | Meitou 0.59.2 |
| **Needs** | The Meitou HUD |
| **License** | [PolyForm Noncommercial 1.0.0](LICENSE.md) |

An unofficial community mod for [Meitou](https://github.com/VlcekM/MeitouClient), the open-source Kenshi client. The Meitou team didn't make it and doesn't endorse it.

## Install

1. [Subscribe on the Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3859914578).
2. Enable **WorkManager** in the Meitou launcher's mod list.
3. Click **Main menu** in the launcher and load your save from there. Don't use **Continue** the first time. It loads the mods your save was made with, so this one won't be on.

![Main menu in the Meitou launcher, next to Continue](images/launcher.jpg)

Steam keeps it up to date.

<details>
<summary><b>Install without Steam</b></summary>

1. Download **WorkManager.zip** from the [latest release](https://github.com/sivert-io/meitou-work-manager/releases/latest).
2. Unzip it into Kenshi's `mods` folder, so you get `Kenshi\mods\WorkManager\WorkManager.dll`. With Steam that's usually `C:\Program Files (x86)\Steam\steamapps\common\Kenshi\mods`.
3. Enable it and start with **Main menu**, as above.

To update, close the game and unzip the new release over the old folder. The game locks the mod while it runs.

</details>

<details>
<summary><b>Build from source</b></summary>

Needs the .NET 11 SDK. Run `.\build.ps1`. It builds the mod and copies it to Kenshi's `mods\WorkManager`. Set `KENSHI_PATH` or pass `-KenshiPath` if Kenshi isn't in Steam's default folder.

</details>

## How to use it

**1. Open the window.** Click **Mods**, just above the command dock in the bottom right, then **Work Manager**. If it's the only mod you have there, the button just says **Work**.

![Work Manager in the Mods menu](images/wm_1_work_button.jpg)

**2. Leave Auto plan on.** It's in the top bar, next to **Managing**. The mod looks at your people, their skills and your stations, and staffs everything for you.

![The Auto plan switch](images/wm_2_auto_plan.jpg)

**3. Pick a Focus** if you want something other than food first: **Battle ready** or **Technology**.

![The Focus buttons](images/wm_4_focus.jpg)

**4. Untick Managed** for anyone you want to run by hand, like a guard. For a quick break, switch off their **Jobs** in the command dock instead: they get no work until you switch it on again. The list is in the bottom right of the window.

![The Managed tick boxes](images/wm_3_managed.jpg)

Got more than one squad? **Manage none** and **Manage all** switch a whole squad at once.

![The people list, grouped by squad](images/wm_7_squads.jpg)

**5. Building something? Click Builders** under **Jobs**, above the station list. The mod picks one to four good engineers your stations can spare. Tick someone to add them, untick to remove them, or turn the whole thing off if you'd rather send people yourself.

![The Builders page](images/wm_6_builders.jpg)

**6. Got prisoners? Click Jailers** under **Jobs**. It needs [Meitou Recruit](https://github.com/sivert-io/meitou-recruit). You see every prisoner and roughly how long they have left, and pick who may join without asking you.

![The Jailers page](images/wm_5_jailers.jpg)

Check the **Work** line under any character's stats to see what they've been given.

The mod plans again every 10 seconds of game time, and right after you change anything, paused or not.

## What it does

**Staffs your stations by skill.** Your best weaponsmith goes to the weapon bench, your best researcher to research. Anyone with 30 or more in a crafting or research skill keeps a place at a bench that uses it.

**Puts food first.** Every farm, stove and silo in the food chain gets a worker before mines and benches do. You can change the order.

**Sends a crew to ripe farms.** A ripe farm, or one whose store is full, pulls in up to 3 people ahead of anything else. The best farmers go first, since a low roll gives nothing. Specialists stay at their benches.

**Keeps machines and farms topped up.** A farm out of water, or a machine with an empty input that nobody works, gets someone to fill it. They go back to their own work after.

**Looks after automatic machines.** An Iron Refinery III, a bread oven or a campfire runs by itself, but someone has to bring what it uses and take away what it makes. Your hauler does that. Without a hauler, someone who can be spared does it.

**Keeps the jobs you give.** Give someone a job yourself, like Robotics or a bench, and it stays, first in their list. Delete a job and that person doesn't get it again. Medic jobs you gave them stay too, and work with Jobs switched off, so your fighters can patch each other up without being sent to work.

**Keeps a medic and a hauler.** Your best medic also treats, splints and rescues people, and goes back to their own work after. They need a first aid kit on them. If they pick someone up too far away for the game to find a bed, the mod sends them to the nearest free bed in your base. With six or more managed people, the one your benches need least does nothing but carry things to storage.

**Has its own builders.** Place a building and one to four of your people go and build it, while everyone else keeps working. They repair damaged buildings and doors too. When there's nothing to build, or no materials for it, they go back to their normal work.

**Trains idle people.** Anyone with nothing to do trains on your dummies until they reach the dummy's cap. With **Weapon XP** on, a melee attack dummy also raises the skill of the weapon they're holding, at half the dummy's rate.

**Says "Inventory full".** When someone stops harvesting because the farm's store is full and walks off to carry the crop away, the words float over their head.

## The window

**Top bar**

| Switch | What it does |
|---|---|
| Managing | Turns the whole mod on or off. |
| Auto plan | The mod orders the stations and sets their rules and worker counts. On by default. |
| Topped up | Empty farms and machines get filled first. On by default. |
| Medic, hauler | Keeps one medic, and one hauler in a base of six or more. On by default. |
| Auto-train | Idle people train on your dummies. |
| Weapon XP | Melee attack dummies also raise weapon skill. |

**Focus** sets the priority order in one click.

| Focus | Order |
|---|---|
| Food first (default) | Food, crops, mining, refining, tech, military, other, training |
| Battle ready | Military, training, food, mining, refining, crops, tech, other |
| Technology | Tech, food, mining, refining, crops, military, other, training |

**Order** numbers the categories from 1 to 8, and 1 gets people first. Click one to pick it up, then click where it should go. Every station in a higher category gets its first worker before a lower category gets any.

| Category | Stations |
|---|---|
| Food | Farms, the grain silo and stoves that feed people |
| Crops | Cotton and hemp farms, drink stills |
| Mining | Mines |
| Refining | Refineries, furnaces, looms |
| Tech | Research, electrical and robotics benches |
| Military | Weapon, armour and bow smithing, leather |
| Other | Medical benches and everything else |
| Training | Dummies |

**Stations** are on the left, most important at the top. Click a row to edit it on the right. **Move up** and **Move down** change its place in the list. Moving a station or changing its rule turns the auto plan off, so your own setup stays put.

| Rule | Who it takes |
|---|---|
| Best skill | The best free person |
| Anyone | Whoever is good at it and isn't needed more somewhere else. Good for farms: your best farmer goes first. |
| Skill at least X | Only people at X or above |
| Skill below X | Only people under X |
| Lowest skill | Trainees |
| Off | Nobody |

**People**, bottom right, shows what each person is doing, and who the medic and the hauler are. Untick **Managed** for one of them and someone else takes over. With more than one squad the list is grouped by squad, and **Manage all** or **Manage none** switches a whole squad at once.

**Builders** is under **Jobs**, above the station list. On **Auto** the mod picks them: one, and one more for every 8 people, up to four. It looks for good engineers your stations can spare. Tick or untick people in the list to choose them yourself, or pick **Off** if you'd rather send people to build by hand.

**Jailers** is next to it when you also have [Meitou Recruit](https://github.com/sivert-io/meitou-recruit). Pick whether they break your prisoners or win them over, and who does it. Each prisoner is listed with their Hunger, Loyalty, Despair and a rough guess of the time left, and you can break, win over or recruit them one by one. Jailers keep their other work and see to prisoners first.

<details>
<summary><b>How it decides, step by step</b></summary>

1. Specialists go to their benches first.
2. Stations then take people in priority order. Each kind of station gets one worker before a second one does, so eight cactus farms can't take everyone before the mine gets a person.
3. Crafting and research benches only take someone with skill 15 or more. If nobody free is that good, the bench stays empty.
4. Each managed person gets a job list, in this order:
   - first aid and rescue, if they're the medic or you gave them the job
   - building and repairing, if they're a builder and there's something to build
   - a ripe farm to harvest or an empty machine to fill, if they were picked for one
   - their own station
   - one free place at a station that has work right now, which stays theirs, so two people don't run to the same one
   - 4 backups from the top priority categories, spread so different people cover different farms
   - 3 backups that use what they're best at
   - training dummies they can still learn from
5. The hauler gets the automatic machines, then a hauling job for every storage you own, the ones for food first.
6. People keep the station they have from one plan to the next, unless someone else is clearly better at it.
7. The game's own job system works down the list. When their station has nothing to do, like a crop that's still growing, they move to the next job.

</details>

## Good to know

- The mod **replaces** a managed person's job list when it takes over, except for roles like Medic and Robotics. Jobs you add after that stay. It remembers the other jobs they had before, like building or guarding, and gives them back when you turn Managed off for them, or Managing off for everyone.
- Before you remove the mod, turn **Managing** off and save, so everyone has their own jobs back.
- People far from all your stations are left alone, so a squad out travelling keeps its own jobs. So does everyone until you have a base.
- Delete a job from someone's list and it stays deleted. To undo it, add the job again, or turn **Managed** off and on for them. For the medic and hauler jobs, turn **Medic, hauler** off and on.
- Works with the Fiefdom mod. Your townspeople keep their jobs, and nobody else is sent to the machines they work at.
- Switch someone's **Jobs** off and they keep their role as medic, hauler or builder. Nobody else gets it while they're on a break.
- Someone who's knocked out gives up their station, and the medic job, until they're back up.
- Only finished stations you own count. Natural resource nodes don't.
- A harvest goes into the farm's own small store. When it's full, someone has to carry it to storage before the harvest can go on. That walk is how the game works.
- **U** opens the window too. You can change the key in the controls, under "Open the work manager".
- Settings are saved with your game.
- Each plan writes `debug.txt` in the mod's folder: every station's rule and workers, and every person's skills, station, current activity and job list.

For labels over your farms and machines, hold Alt with [Meitou Alt Overview](https://github.com/sivert-io/meitou-alt-overview).

## Something not working?

- Check that the mod is on in the launcher, and that you started with **Main menu**, not **Continue**.
- No **Work** button? It needs the Meitou HUD. The **U** key opens the window too.
- Someone won't do what you tell them? The mod may be giving them jobs. Turn **Managed** off for them.
- Still stuck? [Open an issue](https://github.com/sivert-io/meitou-work-manager/issues) with your Meitou version and what you see. A screenshot helps a lot.

<details>
<summary><b>Releasing (for maintainers)</b></summary>

- **GitHub:** push a tag like `v0.2.0`. GitHub Actions builds the mod and attaches the zip to a release.
- **Steam Workshop:** run `.\publish.ps1 -Note "What changed"` on Windows. It uploads through the Steam that's running, so there's nothing to sign in to. You need Kenshi installed. The first run creates a private item and saves its id in `workshop/id.txt` (commit it). Add `-Public` to make it public. An optional `workshop/preview.png` (under 1 MB) becomes the Workshop picture.

</details>

## Thanks

[Marcell Berentei](https://github.com/MarcellBerentei) found and fixed medics who couldn't find a bed, and got the automatic refineries going.

## License

[PolyForm Noncommercial 1.0.0](LICENSE.md). Free to use, share and change for anything noncommercial. Commercial use isn't allowed.

## My other mods

Each mod works on its own. [Get them all in one collection.](https://steamcommunity.com/sharedfiles/filedetails/?id=3861093187) Or see them all at [mods.sivert.io](https://mods.sivert.io).

[![Meitou Alt Overview](https://raw.githubusercontent.com/sivert-io/meitou-alt-overview/main/images/banner.jpg)](https://github.com/sivert-io/meitou-alt-overview)

**[Meitou Alt Overview](https://github.com/sivert-io/meitou-alt-overview)**: Hold Alt to see what every farm and machine is doing.

[![Meitou Recruit](https://raw.githubusercontent.com/sivert-io/meitou-recruit/main/images/banner.jpg)](https://github.com/sivert-io/meitou-recruit)

**[Meitou Recruit](https://github.com/sivert-io/meitou-recruit)**: Pay people to join, or turn your prisoners into recruits.

[![Meitou Item Finder](https://raw.githubusercontent.com/sivert-io/meitou-item-finder/main/images/banner.jpg)](https://github.com/sivert-io/meitou-item-finder)

**[Meitou Item Finder](https://github.com/sivert-io/meitou-item-finder)**: Type a name, and every chest, machine and person that has it lights up.

[![Meitou Alarm Bell](https://raw.githubusercontent.com/sivert-io/meitou-alarm-bell/main/images/banner.jpg)](https://github.com/sivert-io/meitou-alarm-bell)

**[Meitou Alarm Bell](https://github.com/sivert-io/meitou-alarm-bell)**: Ring a bell when raiders come. Fighters take their posts, everyone else hides.

[![Meitou Raid Warning](https://raw.githubusercontent.com/sivert-io/meitou-raid-warning/main/images/banner.jpg)](https://github.com/sivert-io/meitou-raid-warning)

**[Meitou Raid Warning](https://github.com/sivert-io/meitou-raid-warning)**: See who's coming to your base, how many they are and when they get there.

[![Meitou Auto Equip](https://raw.githubusercontent.com/sivert-io/meitou-auto-equip/main/images/banner.jpg)](https://github.com/sivert-io/meitou-auto-equip)

**[Meitou Auto Equip](https://github.com/sivert-io/meitou-auto-equip)**: One click, and everyone puts on the best gear you own.

[![Meitou Shop](https://raw.githubusercontent.com/sivert-io/meitou-shop/main/images/banner.jpg)](https://github.com/sivert-io/meitou-shop)

**[Meitou Shop](https://github.com/sivert-io/meitou-shop)**: People from the towns near you come to your base and buy your stuff.

[![Meitou Rescuer](https://raw.githubusercontent.com/sivert-io/meitou-rescuer/main/images/banner.jpg)](https://github.com/sivert-io/meitou-rescuer)

**[Meitou Rescuer](https://github.com/sivert-io/meitou-rescuer)**: Your wounded get carried to a bed.

[![Meitou Stock Warning](https://raw.githubusercontent.com/sivert-io/meitou-stock-warning/main/images/banner.jpg)](https://github.com/sivert-io/meitou-stock-warning)

**[Meitou Stock Warning](https://github.com/sivert-io/meitou-stock-warning)**: Tells you before the food runs out.

[![Meitou Unload](https://raw.githubusercontent.com/sivert-io/meitou-unload/main/images/banner.jpg)](https://github.com/sivert-io/meitou-unload)

**[Meitou Unload](https://github.com/sivert-io/meitou-unload)**: Everyone empties their bags into the right chests.

[![Meitou Sell Junk](https://raw.githubusercontent.com/sivert-io/meitou-sell-junk/main/images/banner.jpg)](https://github.com/sivert-io/meitou-sell-junk)

**[Meitou Sell Junk](https://github.com/sivert-io/meitou-sell-junk)**: Sell all your rusted swords with one click.
