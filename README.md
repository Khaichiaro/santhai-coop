# Santhai Co-op

**English** | [ภาษาไทย](README.th.md)

A mod for the game Santhai that lets you play in the same world with friends over Steam. Built on BepInEx 5 and HarmonyX.

Made by **Khaichiaro**.

Current version: **0.25.43** (protocol 80). Everyone must use the same version. If versions don't match, the Multiplayer page says you can't join.

> This mod is not made with the game's developers. The repo has no game files and no code taken from the game. Everyone needs their own copy of the game.
> The mod doesn't touch login, Cloud Save or in-game purchases.

---

## Install

Do this on every PC that will play together.

**From the mod's zip file** (BepInEx is included)

1. Close the game.
2. In Steam, right-click Santhai → Manage → Browse local files. This opens the folder with `Santhai.exe`.
3. Extract the zip into that folder, so `winhttp.dll` and the `BepInEx` folder sit next to `Santhai.exe`.
4. Start the game from Steam.
5. The game's front page now has a **Multiplayer** button and a line "Co-op Developed By Khaichiaro" under the game's version line. The game's settings (the gear at the top right) has a **Mods** button under Quality.

**By hand**

1. Install [BepInEx 5.4.23.6 (win x64)](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.6) into the game folder (the one with `Santhai.exe`).
2. Start the game once and close it. BepInEx creates its folders.
3. Put `SanthaiCoop.dll` in `BepInEx/plugins/SanthaiCoop/`.

Always start the game **from Steam**. The mod connects through Steam (no ports to open, no IP addresses).

> **Never run two copies of the game on one PC at the same time.** Both write the same save file and it breaks
> (the game says "Your save file is corrupted" and the character list is gone). Keep a backup of `Santhai_Data\SaveGames` and `Santhai_Data\lsg.es3`.

---

## Playing

The mod's buttons are in Thai. The English meaning is in brackets.

### Host (the one who opens the world)

1. The front page has a **Multiplayer** button under **เริ่มเกม** (Start).
2. On the Multiplayer page press **เริ่มเกม** (Start).
3. The first time, press **สร้าง +** (Create) to make a Multiplayer world. You choose:
   - **เงินใช้ร่วมกัน** (Shared money) or everyone keeps their own wallet
   - **บ้านใกล้กัน** (Houses close together: everyone's house in one yard) or far apart (each player has their own yard, with warps between them)
   - **คู่แต่งงานซ้ำกันได้** (Spouses can be copies): ticked, everyone has their own Chef J and Shino; not ticked, there is one of each in the whole world (see Marriage)
   - **ดินชื้นนานสุด** (Longest soil stays wet): game default / 6 / 12 / 18 hours / 1 day (see Farming)
   - **Number of players**: 2–4

   These belong to the world and can't be changed later (except the number of players).
4. Once you're in the world, it is open for friends.
5. Invite friends in one of three ways: the **เชิญเพื่อน (Steam)** (Invite friend) button on the Multiplayer page, Shift+Tab → right-click a friend → Invite to Game, or send the **โค้ดเข้าร่วม** (Join code, XXX-XXX-XXX on the Multiplayer page, with a copy button).

### Friends

1. Accept the invite in Steam chat, right-click the host in your friends list → **Join Game**, or type the code on the Multiplayer page → **เข้าด้วยโค้ด** (Join with code).
2. The Multiplayer page shows the Steam pictures of everyone in the world. The **เริ่มเกม** (Start) button shows up once the host is in the world.
3. The first time, make a new character for this world. Next time you'll see the same one.
4. You start next to the host. If you played this world before, you come back where you saved.

Friends' characters are kept on the host's PC (`BepInEx\config\SanthaiCoop\worlds\<world>\<SteamID>.es3`). A friend sends their character back every time they save, every 60 seconds, and when they leave. The copy on the friend's own PC is read-only and can't be used for single player.

If a friend accepts an invite while playing their own world, the game saves and goes back to the menu first. To go back to your own world, press **ออกจากโลกเพื่อน** (Leave friend's world) on the Multiplayer page.

---

## What is shared

Two main rules:

- **The host has the real world.** Time, rain, placed things, chests, items on the ground and the list of cut trees are all kept on the host's PC.
- **Whoever enters a map first runs that map.** Monsters, villagers and buff boxes in that map run on that player's PC and everyone else sees them. If that player leaves, someone still in the map takes over with the same health and positions.

### Time and rain
- Time and date follow the host on every PC, from the moment a map loads.
- Rain comes only from the host. Friends' games don't roll their own rain.
- A friend's own save keeps its own date, so going back to single player doesn't jump to the host's date.

### Players
- Position, animation and facing are sent 60 times a second and smoothed to each PC's frame rate.
- Looks, clothes, weapons and colours are sent when they change.
- Character names float above heads.
- Players' effects, sounds, damage numbers, stains and speech are seen and heard by everyone. Sound gets quieter with distance.
- When someone enters or leaves a map you're in, you see the same appear/disappear effect NPCs have.

### Monsters
- Everyone sees the same monsters, with the same position, animation and health.
- Anyone's hits lower the real health. Everyone who hit it gets the same EXP. Drops go into the bag of whoever landed the killing blow (to the ground if the bag is full).
- Monsters can attack anyone, including helpers summoned by skills.
- Monster bodies that fly when killed land in the same spot on every screen.
- Boss carcasses: everyone can carve their own share. The carcass goes away once everyone has taken theirs.

### Villagers
- They walk the same in the map, following the PC that runs it.
- A villager you're talking to or trading with stands still on every screen until you're done.
- Friendship with villagers is per player (it lives in each player's save).

### Things in the world
- Trees, rocks, grass, crates: hits show on every screen, and broken is broken for everyone. Drops go only to whoever broke it.
- Every map remembers this, so players who come later see it gone too. Things that grow back do so on game time.
- Things picked by hand (mushrooms, flowers, fruit) disappear for everyone and grow back together.
- Placed things (furniture, buildings, chests, traps, seeds): placing, picking up or changing shows for everyone right away.

### Chests
- Putting in or taking out shows for everyone right away, even with the chest open.
- Several players can use one chest at once. Nothing gets lost or doubled.

### Items on the ground
- Dropped items show on every screen, and picking one up removes it everywhere. You have to step away from an item you dropped before you can pick it back up (the game's auto pick-up must be on).
- Items vanish after **3 days of the host's game time**.
- Thousands of items in one map don't slow the game down.

### Houses
- Houses close together: one yard, everyone's house in a row, with the owner's name on each house.
- Houses far apart: each player has their own yard, with a warp to the others next to the house and on the road before the yard.
- Each player's house level is their own.
- You can sleep in a friend's bed.

### Farming
- Digging, planting, watering and harvesting show on every screen.
- Crops grow at the speed of whoever planted them (the planter's farming skill), the same on every screen.
- **Longest soil stays wet** (set when making the world): water still goes down little by little like in the game, but the soil won't dry before the set time. "Game default" is exactly like the game.
  Why: the game only lowers water while the map is open. Alone you're usually away, so soil stays wet a long time. With friends someone is almost always there, so water ran out in minutes.
- **Farm animals** (cows, buffaloes, pigs, chickens) belong to everyone: call them to follow, let them go, ride, collect milk/eggs, heal, butcher.
  - Whoever calls an animal to follow takes it into their save. Let go, it goes back to the host's world.
  - An animal following someone can't be called or ridden by others.
  - Ride the buffalo and steer with left/right. You can plough with it. Ploughed rows are the same as hoed ones: everyone sees them and can plant.
  - One shared feed trough per map. The count on a pen counts everyone's animals.
  - You can upgrade a pen while others are in the map. You can't tear a pen down while animals or players are inside.
- **The dog and NPCs that can follow you** (the white bear, Chef J, Shino, Grean) belong to their owner only.
  - Name under the feet: a dog shows only the name its owner gave it. NPCs show "(NPC) ของ (owner)" ("(NPC) of (owner)").
  - Playing with someone else's dog left in a map: the bond goes to the dog's owner. If the owner isn't in the game, the host keeps it and hands it over next time the owner joins.
  - Talking to or giving gifts to someone else's NPC: the friendship is yours, like with any villager.

### Marriage
- One player can marry both Chef J and Shino.
- Worlds with **Spouses can be copies** ticked: everyone marries their own.
- Worlds without it: there is one of each in the world. Whoever proposes later takes them as their own spouse, and the player who lost them has to propose again. There is also only one palm garden.
- The after-wedding talk plays every time, including when you win a spouse back, and Jae Leng has something to say to players who steal someone else's spouse.
- Both spouses' morning gifts go to the chest in your house.

### Sleeping and dying
- Press sleep on a bed. Everyone has to sleep for the night to pass. A bed someone is sleeping in has no button for others.
- When you die, you come back at the house where you last slept.

### Skills
- Every effect a skill makes looks the same on every screen.
- **Helpers summoned by skills** (skeletons, raised dead, ghosts, clones, soldiers, horses and so on): they fight on their owner's PC, others see the same, and monsters on other PCs go after them.
- **Merchant cart / chef food cart**: you can stand on them and bump into them. When a friend pushes one, it moves.
- Farming skills:
  - Magic fertilizer works on anyone's crops.
  - "นายหัวตัวจริง" (The real boss) counts daily money only from crops you planted.
  - "ปักตะไคร้" (Lemongrass rain charm) makes it rain in the whole world, no matter who uses it.
  - "เจ้าแห่งผืนดิน" (Lord of the land): everyone has their own field, with a portal by the well to the others' fields.
- The Wizard's ice wall slows monsters on every screen, whoever cast it.

### Quests and bosses
- Quests are per player and saved in each player's save.
- Bosses and one-of-a-kind things are fought together: the elephant egg, Sundan, the virus boss, the giant alien, the pirate leader, the berserk pilot.
  - Everyone in the world who hasn't beaten that boss yet has to gather at the door first. When all are there, you go in together.
  - Anyone who has been in can go back in alone after dying or leaving. If the boss dies while you're outside, it still counts for you.
  - If you take the kill quest after the boss is already dead, it is counted for you right away. The quest doesn't get stuck.
  - Friends who join later can still fight the boss. It appears for players who haven't beaten it yet.
- The forest people's chief, the giant cave boar, the karma stone and the elephant banana blossom are in maps you walk through. No door is closed, but they can't be hurt until everyone who still needs the kill has been in that map. The kill counts for everyone who took part.
- Boxing rings: one fighter at a time, in turn. Others can come in to watch or sneak in a punch.

### Other
- Shared money (if chosen when making the world): a new character puts their starting money into the shared pot once.
- When the host saves, everyone saves.
- If the host leaves, closes the game or drops, friends are taken back to the menu.
- Opening the bag or the map doesn't stop time in the world.

---

## Chat and commands

| Key | What it does |
|---|---|
| Enter | Open chat (online). Enter again to send |
| `/` | Open the command box (works in single player too) |
| Esc | Cancel |

While typing, game keys don't work. Messages show at the bottom left and as a bubble over the speaker's head. Thai works. Up to 150 characters.

| Command | What it does |
|---|---|
| `/tp` | Warp to the host |
| `/tp name` | Warp to that player. Part of the name is enough |
| `/help` | List commands |

Friends can use commands when the host turns on **อนุญาตคำสั่ง** (Allow commands) on the Multiplayer page. The host can always use them.

![Chat](docs/chat.jpg)

---

## Windows and settings

**F8** opens the status window: who is host, players and ping, Warp buttons, recent log.

**The game's settings page** (gear button) has these added by the mod:

| Slider | What it does |
|---|---|
| ระยะกล้อง (Camera distance) | 5–30 (the game goes up to 15) |
| ขนาด UI ทั้งหมด (UI size) | 50–150%, scales the whole game UI including the mod's windows |
| เสียงเพื่อน (Friends' sounds) | Volume of other players' sounds (default 50%) |

**The Mods button** in the game's settings (the gear at the top right of the front page, under Quality) opens the settings of this mod and every other mod. Changes are saved right away.

All values are in `BepInEx/config/com.santhaicoop.mod.cfg`:

| Section | Setting | Meaning |
|---|---|---|
| General | ToggleWindow | Key for the status window (F8) |
| General | AutoHost | Open a world when the game starts |
| Host | HouseGap | Space between houses (houses close together) |
| Host | FriendsCanJoin / AllowCommands | Who can join, allow commands |
| Host | MaxPlayers and the settings ending in ForNewWorlds | Defaults for the create-world page (set them on that page; they don't show on the Mods page) |
| Display | UiScale / FriendSoundVolume | UI size in the game (the front page and loading screens keep the game's own size), friends' sounds |
| Display | BlackScreenAfterLoad | Keep the screen black after a map loads until the map's shared things have arrived (when friends are in the world) |
| Performance | QuietGameLogs | Don't write the game's info lines to the log (about 50 every frame). Warnings and errors are still written |
| Performance | SharedScans | Game code that searches the whole map every frame (sprinklers, button pop-ups, quest arrow...) shares one search, 4 times a second |
| Performance | FastGroundItems | Items on the ground cost less every frame, and items in a pile settle instead of shaking forever |

The three Performance settings are on by default. Turn one off to get the game's own behaviour back (it changes right away).

Players don't need the same settings. In the Host section only the host's values are used (everyone gets the host's house spacing). Everything else only changes your own game.

The mod's own text (windows, messages, the lines it adds to NPCs) follows the game's language button in Settings: Thai or English.

![Multiplayer button](docs/multiplayer-button.jpg)
![Multiplayer page](docs/multiplayer-panel.jpg)
![Display settings](docs/display-settings.jpg)

---

## Other mods (the Mods folder)

- Put other BepInEx mods in the `Mods` folder next to `Santhai.exe` (not in `BepInEx\plugins`). One folder per mod, or a single .dll. See `Mods\HowToAddMods.txt`.
- They load after the co-op mod, one at a time. If one breaks, the others still work.
- The **Mods** button in the game's settings (gear, under Quality): tick a mod on or off (takes effect after a restart) and change each mod's settings.
- Mods that change gameplay (items, monsters, maps) should be the same on every PC. Mods that only change looks can be on one PC only.
- When you join a host who has mods you don't have, a **Mods ของ host** (Host's mods) window shows up. Tick the ones you want and press download to get them straight from the host. They work after a restart. Only download from hosts you trust: a mod is a program that runs inside your game.

---

## Where data is kept

All of it is in `BepInEx\config\SanthaiCoop\` on the host's PC.

| File | What it holds |
|---|---|
| `mp-worlds.txt` | The Multiplayer worlds and each world's settings |
| `worlds\<world>\<SteamID>.es3` | Each friend's character |
| `worlds\<world>\destroyed-objects.txt` | Trees, rocks and crates broken in every map |
| `worlds\<world>\chests.txt` | What is in every chest |
| `worlds\<world>\ground-items.txt` | Items on the ground and when they were dropped |
| `worlds\<world>\troughs.txt` | Feed level of each map's trough |
| `worlds\<world>\crop-owners.txt` | Who planted which crop |
| `worlds\<world>\pet-bonds.txt` | Dog bonds kept for owners who aren't in the game |

The host saves these when the game saves, every 60 seconds, and when the game closes.

---

## Problems

- The log is `<game folder>/BepInEx/LogOutput.log`. When reporting a problem, send the logs from every PC that was playing at the time. (The file starts over each time the game starts, so copy it before starting the game again.)
- If your character won't move, press **Ctrl+Shift+D**. The mod writes to the log what is locking the controls.
- If the game freezes for more than 10 seconds, the log says which map and which part of the mod was running.

What changed in each version and what's left to do: [docs/DEVLOG.th.md](docs/DEVLOG.th.md) (Thai).

---

## Uninstall

Delete `BepInEx/plugins/SanthaiCoop`, or delete `winhttp.dll` from the game folder to turn off BepInEx entirely, or have Steam check the game files (Properties → Installed Files → Verify integrity of game files).

---

## For developers

### Build

```powershell
dotnet build -c Release
```

The build copies the dll into the game folder (default `D:\SteamLibrary\steamapps\common\Santhai`; change it with `-p:GameDir=...`, or skip copying with `-p:Deploy=false`). Close the game first, or the file is locked.

To make a release zip: copy the previous version's folder in `dist/`, put in the new dll and the files from `package/`, then run `python tools/make-zip.py <folder> <file.zip>` (use this instead of Compress-Archive, because paths in the zip must use `/`).

If you change the format of any message sent between PCs, raise `ProtocolVersion` in `src/Plugin.cs`.

### Layout

| File | What it does |
|---|---|
| `Plugin.cs` | Mod entry point, config, Harmony patches in groups (if one group fails, the rest still work) |
| `CoopSession.cs`, `SteamTransport.cs`, `Protocol.cs` | Steam lobby, sending/receiving, all message types |
| `CoopFlow.cs`, `MpWorlds.cs`, `LoadCover.cs` | Joining a world, Multiplayer worlds, friends' characters kept on the host, black screen after a map load |
| `MultiplayerMenu.cs`, `MainMenuPatch.cs`, `CoopUI.cs` | Front page buttons and credit line, Multiplayer page, F8 window |
| `ModManager.cs`, `ModSync.cs`, `GameSkin.cs` | The Mods folder and Mods page, downloading mods from the host, the game's own pictures used to draw windows |
| `PlayerSync.cs`, `RemoteAvatar.cs`, `PlayerProxies.cs` | Other players' characters, stand-ins for monsters to aim at |
| `MonsterSync.cs`, `CombatSync.cs`, `NpcPose.cs`, `LookSync.cs`, `GameTemplates.cs`, `PrefabCache.cs` | Shared monsters, actions on monsters run by another PC, monster/villager poses and looks |
| `VillagerSync.cs` | Villagers |
| `WorldSync.cs`, `WorldEvents.cs` | Time and rain, things in maps that show by each player's story progress |
| `WorldObjectSync.cs` | Trees, rocks, crates, falling logs, flying monster bodies |
| `PlacedSync.cs`, `ChestSync.cs`, `GroundItemSync.cs`, `PickSync.cs` | Placed things, chests, items on the ground, things picked by hand |
| `CropOwners.cs`, `CropWater.cs`, `FarmSkills.cs`, `PlowHoles.cs` | Farming: who planted, soil water, farming skills, ploughing |
| `AnimalSync.cs`, `FarmBuildings.cs`, `SaddleSteer.cs` | Farm animals, pens, riding the buffalo |
| `StaySync.cs`, `PetCare.cs`, `QuestPeople.cs`, `DropRules.cs` | Pets and followers, playing with others' dogs, per-player NPCs, why a follower can't be left somewhere |
| `Marriage.cs`, `SpouseShare.cs` | Marriage, one-spouse-each-in-the-world mode |
| `HomeMaps.cs`, `HouseYard.cs`, `HouseLevels.cs` | Each player's house, yards, warps, private fields |
| `SleepSync.cs` | Sleeping, dying and coming back |
| `EffectSync.cs`, `FxSync.cs`, `LiveSync.cs`, `IceWallSync.cs`, `DockBoats.cs` | Effects, sounds, numbers, live skill objects and helpers, ice wall, raft and boat |
| `CorpseSync.cs`, `BuffBoxSync.cs`, `MoneySync.cs` | Monster carcasses, buff boxes, shared money |
| `BossGate.cs`, `BoxingRings.cs` | Story bosses: waiting at the door, going in together, kill credit for everyone; boxing rings |
| `CoopChat.cs` | Chat and commands |
| `GamePerf.cs`, `Perf.cs`, `MapRenderFix.cs` | Making the game lighter, timing each part of the mod, fixing maps drawn pink |
| `DisplaySettings.cs`, `DebugPanel.cs`, `Watchdog.cs`, `QuestDump.cs` | Display/sound settings, debug window (hidden; see `CoopChat.cs` for how to show it), freeze watchdog, quest list dump |

Dev log (Thai): [docs/DEVLOG.th.md](docs/DEVLOG.th.md). Older history: [docs/CHANGELOG.md](docs/CHANGELOG.md). The game's quest list: [docs/quests.md](docs/quests.md).

---

## Credits

- **Santhai Co-op** by Khaichiaro
- **Santhai**, a game by Hardworker Studio (Rachan Neamprasert)
- [BepInEx](https://github.com/BepInEx/BepInEx) (LGPL-2.1) and [HarmonyX](https://github.com/BepInEx/HarmonyX) (MIT)
