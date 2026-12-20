# Meitou Work Manager

An unofficial community code mod for [Meitou](https://github.com/VlcekM/MeitouClient), the open-source Kenshi client. Not made or endorsed by the Meitou team.

Everyone goes where their skills fit best. People with nothing to do train.

## Use

Click **Work** above the command dock (Meitou HUD) to open the window. Under each character's stats, a **Work** line shows what the mod has them doing. You can also bind a key to "Open the work manager" in the controls. J is the game's Rescue key, so the mod has no default key.

- **Top bar:**
  - **Auto plan** (on by default): the mod orders the stations and sets their rules and worker counts itself.
  - **Keep topped up** (on by default): a farm out of water, or a machine with an empty input that nobody works, gets someone to fill it first. They then go back to their own work.
  - **Managing:** turns the whole mod off.
  - **Auto-train:** idle people train on your dummies.
  - **Weapon XP:** weapon skill also rises at melee attack dummies.
- **Focus:** one-click priority orders. **Food first** (default), **Battle ready** (weapon, armour and bow benches, then training) or **Technology** (research, electrical and robotics benches).
- **Priority:** the station categories in order: Food, Crops & drinks, Mining, Refining, Technology, Military, Other, Training. Click one to move it up a place. The auto plan gives every station in a higher category its first worker before a lower category gets any. Picking a focus or moving a category turns the auto plan on.
- **Left:** your stations, top = most important. Move them with ^ and v. Click a station's row to edit it. Moving a station turns the auto plan off.
- **Right:** who that station takes, and how many. Changing a rule turns the auto plan off.
  - **Best skill:** the best free person for it.
  - **Anyone:** whoever the skilled stations below need least (good for farms).
  - **Skill at least X / Skill below X:** only people over or under a threshold.
  - **Lowest skill:** trainees.
  - **Off:** nobody is sent there.
- **People:** what each person is doing. Turn **Managed** off for anyone you want to control by hand.

## The auto plan

- **Order:** by the priority categories (food first by default). Food is every farm, stove and silo in the food chain. Cotton, hemp and drink stills are "Crops & drinks".
- **Rules:** crafting and research benches take the best person with skill 15 or more. If nobody free is that good, the bench stays empty. Everything else takes "Anyone".
- **Workers:**
  1. Specialists come first. Anyone with 30+ in a crafting or research skill gets a place at a bench that uses it.
  2. The kinds of station then take turns, one worker each turn. Within a kind, each different station gets a worker before a repeat does, so eight cactus farms don't take everyone before the mine gets a person.

## How it decides

Every 10 seconds of game time, and right after any change (paused too):

1. Specialists go to their benches. Then stations take people in rank order, each taking the best free people its rule allows, up to its worker count.
2. Each managed person's job list is **replaced** with:
   - their station
   - up to 3 backup stations with room, the ones that use what they're best at
   - training dummies they can still learn from

   Their own jobs (hauling, medic, rescue, building) are wiped.
3. The game's job system runs the list. If the station is blocked or idle (a farm between plantings, a bench with no input), the person moves on to a backup, then training.

Settings are saved with the game.

**Weapon XP:** while someone trains at a melee attack dummy with a weapon out, that weapon's skill also rises, at half the dummy's rate and up to the dummy's cap. The base game doesn't do this.

## Notes

- Managed people don't haul or heal anymore. Keep a hauler and a medic unmanaged.
- Only finished stations you own count. Natural resource nodes are not included.
- **Debug:** every solve rewrites `debug.txt` in the mod's folder. It lists each station's rule, workers and assigned people, and each person's work skills, assignment, current activity and job list.
- Build: `.\build.ps1` (needs the .NET 11 SDK). It builds and copies the mod to Kenshi's `mods\WorkManager`.
- Hold-Alt farm and machine labels moved to their own mod, [Meitou Alt Overview](https://github.com/sivert-io/meitou-alt-overview).

## License

[PolyForm Noncommercial 1.0.0](LICENSE.md): free to use, share and change for any noncommercial purpose. Commercial use isn't allowed.
