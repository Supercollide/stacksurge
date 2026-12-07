# Achievements in Remote Config

The game's achievements are listed in `Assets/Resources/Achievements.json`. To change them without an app update, set the Remote Config key `achievements` to a list in the same shape.

## How to change them

1. In the Unity Cloud dashboard, open Remote Config with the **production** environment selected.
2. Add a setting with the key `achievements` and the type JSON. Paste in the whole of `Assets/Resources/Achievements.json`.
3. Make your changes and publish.

Players get the new list the next time they open the game: it arrives during the loading screen, before any badge is handed out. If the game is already open, they get it within 30 minutes, once they're back on the menu. Each phone keeps the last list it received, so the list still applies offline. Only a phone that has never been online with this version uses the list built into the app, and it switches as soon as it gets yours.

To go back to the built-in list, delete the key.

## Fields

| Field | What it does |
|---|---|
| `key` | The achievement's ID. Earned badges and the badge on each profile are saved by key, so keep it the same. A new key makes a new achievement. Use only a-z, 0-9 and `_`. |
| `name` | Shown on the tile, in the details, and in toasts. |
| `stat` | What it counts. See the list below. |
| `section` | `records` or `awards`. Only best-ever stats can be records. The first record is the big tile; the others go two to a row. |
| `art` | The badge set, as `shape-colour`, for example `shield-master`. See the list below. |
| `color` | Optional, as `#RRGGBB`. Used for the tier meter and the profile card's band. By default it's the art's own colour. |
| `goals` | Exactly 10 numbers, each higher than the one before. |
| `goal` | How a goal reads, with `{n}` for the number: `"a chain of {n}"` becomes "a chain of 28". |
| `goalOne` | Optional. How the goal reads when it's 1: `"1 perfect clear"`. |

The achievements appear on screen in the same order as in the list.

## What happens when you change things

- A player's badges always match their numbers under the current goals.
- Raising a goal takes that tier away from everyone below the new goal, including the badge on their profile. They get it back, with the "New badge" toast, when they reach it.
- Lowering a goal gives the tier to everyone already past it, with the "New badge" toast.
- Removing an achievement hides it. The numbers behind it keep counting, so the badges come back if it returns.
- An achievement the game can't use is left out: the wrong number of goals, goals that don't go up, or a stat that version of the game doesn't count. If nothing in the list can be used, the game keeps the list it had.
- There are always 10 tiers. Tiers 1 to 10 use pictures 1, 2, 3, 5, 6, 7, 9, 10, 11 and 12 of the badge set.

## Stats

| `stat` | Counts | Kind |
|---|---|---|
| `best_score` | Best score in one run | record |
| `longest_run` | Longest run, in seconds | record |
| `longest_chain` | Longest chain (clears in a row, each within 3 seconds of the last) | record |
| `longest_streak` | Longest daily streak, in days | record |
| `runs` | Runs finished (game over; a run ended from the pause menu doesn't count) | total |
| `row_clears` | Row clears | total |
| `perfect_clears` | Perfect clears | total |
| `bombs` | Bombs set off | total |
| `combos` | Clears made within 3 seconds of the one before | total |
| `chains` | Chains of 2 or more clears | total |
| `daily_challenge_days` | Days with all 3 daily challenges done | total |
| `days_played` | Days with at least one finished run, the same days the streak counts | total |
| `time_played` | Every run's length added up, in seconds | total |
| `points` | Every run's score added up | total |

`combos`, `chains`, `days_played`, `time_played` and `points` start counting from the version with 10 tiers, so everyone starts those at 0.

Goals for `longest_run` and `time_played` are in seconds: 390 is 6:30. In the goal text, `{n}` for `longest_run` reads "6-minute" on whole minutes and "6:30" otherwise, so `"a {n} run"` works for both. For `time_played` it reads "20 hours" or "90 minutes".

A new kind of stat needs an app update. Achievements built on it are left out by older versions of the game.

## Badge art

Shapes: `diamond`, `hexagon`, `shield`.
Colours: `amethyst`, `bronze`, `gold`, `master`, `onyx`, `platinum`, `ruby`, `sapphire`, `silver`, `wood`.

Every combination is in the game (for example `hexagon-ruby`). The pictures are in `Assets/Resources/Badges`, named `shape-colour-step.png`.

## Setting goals from real numbers

At the end of each run the game sends a `runEnded` event to Unity Analytics, from players who allow usage data. Unity drops custom events it doesn't know, so set this up once before the update goes out:

1. In the Unity Cloud dashboard, open Analytics, then Event Manager, with the **production** environment selected.
2. Create a custom event called `runEnded`.
3. Give it these parameters: `runCompleted` as a boolean (false when the run was ended from the pause menu), and `runScore`, `runSeconds`, `longestChain`, `combos`, `chainsMade`, `rowClears`, `perfectClears`, `bombs`, `match5s` and `dailyStreak` as integers.

Runs played before the event exists aren't counted, and the Editor never sends it.

For a record such as `longest_chain`, look at each player's best run, not at every run. For a total such as `combos`, add up each player's runs.

## Checking what a phone is using

The game writes lines starting with `[AchievementCatalog]` to the device log. They say which list is in use, and which achievements were left out and why:

```bash
adb logcat -s Unity | grep AchievementCatalog
```
