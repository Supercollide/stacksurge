// UGS Cloud Code Script: SetPlayerStreak
// Corrects one player's streak by hand, by writing it into their Cloud Save (key "streak"). Their game reads that
// record at sign-in and after every finished game, and joins it to its own streak.
//
// It only works for a player on the app version after 1.0.7. Versions up to 1.0.7 keep the streak in a file on the
// phone and never read Cloud Save, so nothing changes for them until they update: the record then waits for them.
//
// Run it by hand: Dashboard > Cloud Code > Scripts > SetPlayerStreak > Run Code. Save it but don't publish it, so no
// player can call it.
//
// Parameters (declare them on the script in the Dashboard):
//   player      (String, required)  - the player's ID, or their name as the leaderboard shows it.
//   streak      (Numeric, required) - how many days in a row to give them, counting lastPlayDay itself.
//   lastPlayDay (String, required)  - the last day they finished a game, as yyyy-MM-dd on THEIR calendar, not yours
//                                     and not UTC. Normally their today or their yesterday.
//   apply       (Boolean)           - false or empty: only show what would be written. true: write it.
//
// How their game uses it. A streak is a run of days in a row ending on lastPlayDay. The game joins this run to the
// run on the phone when the two touch or overlap, and shows the whole length. So after giving 11 days ending on the
// 18th, a player whose own streak has kept going since shows 12 on the 19th and 13 on the 20th, whenever they update.
// If their own streak broke after lastPlayDay, the phone's newer, shorter run stands and this one is ignored.
// It never lowers a streak the phone already has.

const { DataApi } = require("@unity-services/cloud-save-1.4");
const { LeaderboardsApi } = require("@unity-services/leaderboards-2.0");

const KEY = "streak";
const ALL_TIME = "all_time_highs"; // where a name is looked up
const PAGE = 1000;
const DAY_MS = 24 * 3600 * 1000;
const MAX_STREAK = 3650;
const LOOKS_LIKE_ID = /^[A-Za-z0-9_-]{20,64}$/;

module.exports = async ({ params, context, logger }) => {
  const wanted = String(params.player || "").trim();
  if (!wanted) throw new Error('Enter "player": the player ID, or the name the leaderboard shows.');
  const streak = Number(params.streak);
  if (!Number.isInteger(streak) || streak < 1 || streak > MAX_STREAK) {
    throw new Error(`"streak" must be a whole number from 1 to ${MAX_STREAK}.`);
  }
  const lastPlayDay = String(params.lastPlayDay || "").trim();
  const dayMs = Date.parse(lastPlayDay + "T00:00:00Z");
  if (!/^\d{4}-\d{2}-\d{2}$/.test(lastPlayDay) || isNaN(dayMs) || new Date(dayMs).toISOString().slice(0, 10) !== lastPlayDay) {
    throw new Error('"lastPlayDay" must be a real date written as yyyy-MM-dd, for example 2026-12-18.');
  }
  const utcToday = Date.parse(new Date().toISOString().slice(0, 10) + "T00:00:00Z");
  // No time zone is more than a day ahead of UTC.
  if (dayMs > utcToday + DAY_MS) throw new Error(`"lastPlayDay" ${lastPlayDay} hasn't started anywhere yet.`);
  const apply = params.apply === true || params.apply === "true";
  const projectId = context.projectId;

  const who = await findPlayer(new LeaderboardsApi(context), projectId, wanted);
  if (who.many) {
    return {
      result: `"${wanted}" fits ${who.many.length} players. Run it again with one of these IDs as "player".`,
      players: who.many.map((p) => `${p.name}: ${p.id}`),
    };
  }
  if (!who.id) {
    return { result: `No player called "${wanted}" on the all-time leaderboard${who.boardError ? ` (${who.boardError})` : ""}. Check the spelling, or use the player ID.` };
  }
  const label = `${who.name || "(name unknown)"} (${who.id})`;

  const data = new DataApi(context);
  let item;
  try {
    const { data: body } = await data.getItems(projectId, who.id, [KEY]);
    item = (body.results || []).find((r) => r.key === KEY);
  } catch (e) {
    throw new Error(`Couldn't read the Cloud Save of ${who.id}: ${describe(e)}.`);
  }
  const old = item ? parse(item.value) : null;

  const record = {
    streak,
    lastPlayDay,
    savedUtc: new Date().toISOString().slice(0, 19) + "Z",
    appVersion: (old && old.appVersion) || "",
    offsetMin: Number(old && old.offsetMin) || 0,
    unityOffsetMin: Number(old && old.unityOffsetMin) || 0,
    days: old && Array.isArray(old.days) ? old.days : [],             // the play log is kept as it is
    streakEnds: old && Array.isArray(old.streakEnds) ? old.streakEnds : [],
  };

  const firstDay = new Date(dayMs - (streak - 1) * DAY_MS).toISOString().slice(0, 10);
  const answer = {
    result: `${label}: ${apply ? "set" : "would set"} the streak to ${streak} day${streak === 1 ? "" : "s"}, ${firstDay} to ${lastPlayDay}.`,
    before: old ? `streak ${Number(old.streak) || 0}, last finished game ${old.lastPlayDay || "(none)"}, saved by app version ${old.appVersion || "?"}` : "no streak record",
    theirGame: old
      ? "Their game reads this at its next sign-in or finished game."
      : "Their game has never saved a streak record, so they are on app version 1.0.7 or older, or haven't been online since updating. Nothing changes on their phone until they open the newer version; this record waits for them.",
    joining: "Their phone joins this run to its own when the two touch or overlap. If their own streak broke after lastPlayDay, the phone's shorter run stands.",
  };
  const notes = [];
  if (dayMs < utcToday - 2 * DAY_MS) {
    notes.push(`${lastPlayDay} is more than two days back. On its own this run has already run out; it only counts if the phone's own streak reaches back to ${new Date(dayMs + DAY_MS).toISOString().slice(0, 10)} or earlier.`);
  }
  if (old && (Number(old.streak) || 0) > streak && old.lastPlayDay >= lastPlayDay) {
    notes.push(`Their record already holds a longer streak (${Number(old.streak)}). Their phone keeps its own run, so this won't shorten it.`);
  }
  if (notes.length) answer.notes = notes;

  if (!apply) {
    answer.next = 'Nothing was written. Run it again with apply = true to write it.';
    logger.info(answer.result);
    return answer;
  }

  try {
    // The write lock makes Unity refuse the write if the player's game saved in between, instead of losing its save.
    const body = { key: KEY, value: record };
    if (item && item.writeLock) body.writeLock = item.writeLock;
    await data.setItem(projectId, who.id, body);
  } catch (e) {
    const status = e && e.response ? e.response.status : undefined;
    if (status === 409) throw new Error("The player's game saved its record at the same moment. Nothing was written: run it again.");
    throw new Error(`Couldn't write the Cloud Save of ${who.id}: ${describe(e)}. Nothing was changed.`);
  }
  logger.info(answer.result);
  return answer;
};

// The player by ID, or by their leaderboard name ("Addi#3310", or "Addi" in any letter case).
async function findPlayer(api, projectId, wanted) {
  let entries = [];
  let boardError;
  try {
    for (;;) {
      const { data } = await api.getLeaderboardScores(projectId, ALL_TIME, false, entries.length, PAGE);
      const page = data.results || [];
      entries = entries.concat(page);
      const total = typeof data.total === "number" ? data.total : undefined;
      if (page.length === 0 || (total !== undefined ? entries.length >= total : page.length < PAGE)) break;
    }
  } catch (e) {
    boardError = `couldn't read the leaderboard: ${describe(e)}`;
  }
  const byId = entries.find((e) => e.playerId === wanted);
  if (byId) return { id: byId.playerId, name: byId.playerName };
  const want = wanted.toLowerCase();
  const byName = entries.filter((e) => {
    const name = String(e.playerName || "").toLowerCase();
    return name !== "" && (name === want || name.split("#")[0] === want);
  });
  if (byName.length === 1) return { id: byName[0].playerId, name: byName[0].playerName };
  if (byName.length > 1) return { many: byName.map((e) => ({ id: e.playerId, name: e.playerName })) };
  // Not on the board (no finished game yet, or the board couldn't be read): still try it as an ID.
  if (LOOKS_LIKE_ID.test(wanted)) return { id: wanted, name: null };
  return { boardError };
}

function parse(value) {
  if (typeof value === "string") {
    try { return JSON.parse(value) || {}; } catch (e) { return {}; }
  }
  return value && typeof value === "object" ? value : {};
}

function describe(e) {
  const status = e && e.response ? e.response.status : undefined;
  const detail = e && e.response && e.response.data ? (e.response.data.detail || e.response.data.title) : undefined;
  return [status, detail || (e && e.message)].filter(Boolean).join(" ");
}
