// UGS Cloud Code Script: PlayerStreakLog
// Shows what one player's game saved about their streak in Cloud Save (key "streak"): the streak, each day with a
// finished game, the days without one, and every time a streak ran out. Use it to check a report such as "I played
// every day and my streak still ended". It only reads: nothing is written.
//
// Run it by hand: Dashboard > Cloud Code > Scripts > PlayerStreakLog > Run Code. Save it but don't publish it, so no
// player can call it.
//
// Parameter (declare it on the script in the Dashboard):
//   player (String, required) - the player's ID, or their name as the leaderboard shows it ("Addi" or "Addi#3310").
//                               If a name fits more than one player, the answer lists them.
//
// What the answer can and can't prove:
//   - The record exists from the app version after 1.0.7. Older versions save none; use PlayerDailyScores for those.
//   - Days are the player's own local days, as their phone counted them. Times are shown on their clock.
//   - Only finished games are logged. A game ended from the pause menu counts for nothing and isn't here.
//   - The log starts on the day the player first opened a version that keeps it, and holds the last 60 play days.
//   - The phone uploads after a finished game and at sign-in, so games played offline show up once it's online again.
//   - Each day carries two readings of the phone's time zone: Android's and Unity's. The game counts days by Android's.
//     Where they differ, an older version (which trusted Unity) would have changed day at the wrong hour.

const { DataApi } = require("@unity-services/cloud-save-1.4");
const { LeaderboardsApi } = require("@unity-services/leaderboards-2.0");

const KEY = "streak";
const ALL_TIME = "all_time_highs"; // where a name is looked up: everyone who has finished a game is on it
const PAGE = 1000;
const DAY_MS = 24 * 3600 * 1000;
const LOOKS_LIKE_ID = /^[A-Za-z0-9_-]{20,64}$/;

module.exports = async ({ params, context, logger }) => {
  const wanted = String(params.player || "").trim();
  if (!wanted) throw new Error('Enter "player": the player ID, or the name the leaderboard shows.');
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

  let item;
  try {
    const { data } = await new DataApi(context).getItems(projectId, who.id, [KEY]);
    item = (data.results || []).find((r) => r.key === KEY);
  } catch (e) {
    throw new Error(`Couldn't read the Cloud Save of ${who.id}: ${describe(e)}.`);
  }
  const label = `${who.name || "(name unknown)"} (${who.id})`;
  if (!item) {
    return {
      result: `${label} has no streak record.`,
      why: "Their game hasn't saved one: they are on app version 1.0.7 or older, or haven't been online since updating. Use PlayerDailyScores for their past days.",
    };
  }

  const record = parse(item.value);
  const days = (Array.isArray(record.days) ? record.days : []).filter((d) => d && isDay(d.Day));
  days.sort((a, b) => (a.Day < b.Day ? 1 : a.Day > b.Day ? -1 : 0)); // newest first
  const ends = Array.isArray(record.streakEnds) ? record.streakEnds.filter(Boolean) : [];
  const offsetMin = Number.isFinite(Number(record.offsetMin)) ? Number(record.offsetMin) : 0;
  const theirToday = new Date(Date.now() + offsetMin * 60000).toISOString().slice(0, 10);

  // Every day from the first logged one to their today, newest first.
  const byDay = new Map(days.map((d) => [d.Day, d]));
  const lines = [];
  const missed = [];
  if (days.length) {
    const first = Date.parse(days[days.length - 1].Day + "T00:00:00Z");
    for (let t = Date.parse(theirToday + "T00:00:00Z"); t >= first; t -= DAY_MS) {
      const day = new Date(t).toISOString().slice(0, 10);
      const d = byDay.get(day);
      if (d) lines.push(describeDay(d));
      else if (day === theirToday) lines.push(`${day}: no finished game yet (their today)`);
      else { lines.push(`${day}: no finished game`); missed.push(day); }
    }
    // A day ahead of "their today" can exist when the phone's time zone changed since the upload.
    days.filter((d) => d.Day > theirToday).reverse().forEach((d) => lines.unshift(describeDay(d)));
  }

  const zoneCheck = clockCheck(days, ends, record);
  const answer = {
    result: `${label}: streak ${num(record.streak)}, last finished game on ${record.lastPlayDay || "(none)"}. `
      + `${days.length} day${days.length === 1 ? "" : "s"} logged, ${missed.length} missed in between.`,
    saved: `${when(record.savedUtc, offsetMin)} by app version ${record.appVersion || "?"}, phone clock ${zone(offsetMin)}`,
    timeZoneCheck: zoneCheck,
    days: lines,
    daysWithoutAFinishedGame: missed,
    streaksThatRanOut: ends.length
      ? ends.slice().reverse().map(describeEnd)
      : ["None noted since this record began."],
  };
  if (!days.length) {
    answer.days = ["No finished game logged yet. The log starts with the first game finished on a version that keeps it."];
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

function describeDay(d) {
  const games = num(d.Games);
  const off = Number(d.OffsetMin) || 0;
  let out = `${d.Day}: ${games} game${games === 1 ? "" : "s"}, best ${fmt(Number(d.Best))}`;
  const first = clock(d.FirstUtc, off);
  const last = clock(d.LastUtc, off);
  if (first && last) out += first === last ? `, ended ${last}` : `, first ended ${first}, last ${last}`;
  out += ` their time (${zone(off)}), streak ${num(d.Streak)} after`;
  return out;
}

function describeEnd(e) {
  const off = Number(e.OffsetMin) || 0;
  return `A streak of ${num(e.Was)} ran out. Last finished game on ${e.LastPlayDay || "?"}; `
    + `the game noticed on ${e.SeenDay || "?"} at ${clock(e.SeenUtc, off) || "?"} their time (${zone(off)}).`;
}

// Compares Android's reading of the phone's time zone with Unity's, wherever both were written down.
function clockCheck(days, ends, record) {
  const differ = [];
  const note = (what, a, u) => {
    if (Number.isFinite(Number(a)) && Number.isFinite(Number(u)) && Number(a) !== Number(u)) {
      differ.push(`${what}: Android ${zone(Number(a))}, Unity ${zone(Number(u))}`);
    }
  };
  days.forEach((d) => note(d.Day, d.OffsetMin, d.UnityOffsetMin));
  ends.forEach((e) => note(`streak end seen ${e.SeenDay || "?"}`, e.OffsetMin, e.UnityOffsetMin));
  note("last upload", record.offsetMin, record.unityOffsetMin);
  if (!differ.length) return "Android and Unity agreed on the phone's time zone every time.";
  return {
    finding: `Unity read this phone's time zone wrong ${differ.length} time${differ.length === 1 ? "" : "s"}. `
      + "This version counts days by Android's reading, so the streak was unaffected; an older version would have changed day at Unity's midnight.",
    where: differ,
  };
}

function parse(value) {
  if (typeof value === "string") {
    try { return JSON.parse(value) || {}; } catch (e) { return {}; }
  }
  return value && typeof value === "object" ? value : {};
}

function isDay(s) {
  return typeof s === "string" && /^\d{4}-\d{2}-\d{2}$/.test(s) && !isNaN(Date.parse(s + "T00:00:00Z"));
}

// "18:41" on the player's clock, or "" when the time wasn't recorded.
function clock(utc, offsetMin) {
  const t = utc ? Date.parse(utc) : NaN;
  return isNaN(t) ? "" : new Date(t + offsetMin * 60000).toISOString().slice(11, 16);
}

// "2026-12-17 18:41 their time (2026-12-17 23:41 UTC)"
function when(utc, offsetMin) {
  const t = utc ? Date.parse(utc) : NaN;
  if (isNaN(t)) return "Saved at an unrecorded time";
  const local = new Date(t + offsetMin * 60000).toISOString();
  const z = new Date(t).toISOString();
  return `Saved ${local.slice(0, 10)} ${local.slice(11, 16)} their time (${z.slice(0, 10)} ${z.slice(11, 16)} UTC)`;
}

// "UTC-5", "UTC+5:30", "UTC+0"
function zone(offsetMin) {
  const m = Math.round(Number(offsetMin) || 0);
  const abs = Math.abs(m);
  const mins = abs % 60;
  return `UTC${m < 0 ? "-" : "+"}${Math.floor(abs / 60)}${mins ? ":" + String(mins).padStart(2, "0") : ""}`;
}

function num(n) {
  return Number.isFinite(Number(n)) ? Math.round(Number(n)) : 0;
}

function fmt(n) {
  return Number.isFinite(n) ? Math.round(n).toLocaleString("en-US") : "?";
}

function describe(e) {
  const status = e && e.response ? e.response.status : undefined;
  const detail = e && e.response && e.response.data ? (e.response.data.detail || e.response.data.title) : undefined;
  return [status, detail || (e && e.message)].filter(Boolean).join(" ");
}
