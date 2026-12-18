// UGS Cloud Code Script: PlayerDailyScores
// Lists one player's score on the daily leaderboard for today and for every past day Unity still keeps, newest first.
// Use it to check a report such as "I played every day and my streak still ended". It only reads: nothing is written.
//
// Run it by hand: Dashboard > Cloud Code > Scripts > PlayerDailyScores > Run Code. Save it but don't publish it, so no
// player can call it.
//
// Parameters (declare them on the script in the Dashboard):
//   player         (String, required) - the player's ID, or their name as the leaderboard shows it ("Addi" or
//                                       "Addi#3310"). If a name fits more than one player, the answer lists them.
//   startDay       (Numeric)          - where to carry on: 0 or empty is today, 1 yesterday, and so on. Cloud Code
//                                       stops a script after 15 seconds; the answer says what to enter next.
//
// What the answer can and can't prove:
//   - A board day is a UTC day (the board resets at 00:00 UTC). The streak counts the player's local days.
//   - A day keeps one score per player, the best one. Unity's board lists don't say at what time it was set, and
//     other games that day leave no trace. So this can't show which of the player's local days a game fell on.
//   - In app versions 1.0.2 to 1.0.7 (from 7 Dec 2026) a game ended from the pause menu put its score on the board
//     without counting toward the streak. So for those versions a score on a day doesn't prove a finished game.
//   - From the version after 1.0.7 the game keeps an exact log of finished games in the player's Cloud Save (key
//     "streak"). The PlayerStreakLog script reads it. Prefer that when the player has one.

const { LeaderboardsApi } = require("@unity-services/leaderboards-2.0");

const DAILY = "daily_highs";
const PAGE = 1000;            // entries per request
const PARALLEL = 4;           // requests at once
const STOP_READING_MS = 9000; // leaves time to answer inside Cloud Code's 15 s

module.exports = async ({ params, context, logger }) => {
  const started = Date.now();
  const wanted = String(params.player || "").trim();
  if (!wanted) throw new Error('Enter "player": the player ID, or the name the leaderboard shows.');
  const startDay = Math.max(0, Math.floor(Number(params.startDay) || 0));
  const projectId = context.projectId;
  const api = new LeaderboardsApi(context);

  // Every day Unity has, newest first: 0 is today (the live board), then the archived days.
  const listed = await step("list the archived days", versions(api, projectId));
  const archived = listed.list
    .map((v) => ({ id: v.id, start: toDate(v.start), end: toDate(v.end) }))
    .sort((a, b) => time(b) - time(a));
  const days = [{ id: null, start: latestEnd(listed.list), end: null }].concat(archived);

  const found = [];   // { label, entry } for days with a score
  const missing = []; // labels of days without one
  const unread = [];
  const players = new Map(); // playerId -> name, for everyone the name fits
  let next = startDay;
  let slowDown = false;
  while (next < days.length && Date.now() - started < STOP_READING_MS) {
    const batch = days.slice(next, next + PARALLEL);
    const results = await Promise.allSettled(batch.map((d) => readAll((offset) => d.id === null
      ? api.getLeaderboardScores(projectId, DAILY, false, offset, PAGE)
      : api.getLeaderboardVersionScores(projectId, DAILY, d.id, false, offset, PAGE))));
    if (results.some((r) => r.status === "rejected" && statusOf(r.reason) === 429)) { slowDown = true; break; }
    results.forEach((r, i) => {
      const label = dayLabel(batch[i]);
      if (r.status === "rejected") { unread.push(`${label}: couldn't read it (${describe(r.reason)})`); return; }
      const mine = r.value.entries.filter((e) => fits(e, wanted));
      mine.forEach((e) => players.set(e.playerId, e.playerName || "(no name)"));
      if (mine.length === 0) missing.push(label);
      else mine.forEach((e) => found.push({ label, entry: e, of: r.value.total }));
    });
    next += batch.length;
  }

  if (players.size > 1) {
    return {
      result: `"${wanted}" fits ${players.size} players. Run it again with one of these IDs as "player".`,
      players: [...players].map(([id, name]) => `${name}: ${id}`),
    };
  }

  const lines = found.map(describeDay);
  const who = players.size === 1 ? [...players][0] : null;
  const answer = {
    result: who
      ? `${who[1]} (${who[0]}): a score on ${found.length} of the ${found.length + missing.length} days read.`
      : `No score from "${wanted}" on any of the ${missing.length} days read. Check the spelling, or use the player ID.`,
    daysWithAScore: lines,
    daysWithoutAScore: missing,
    reminder: "Board days are UTC days and keep only the day's best score, without its time. In versions 1.0.2 to 1.0.7, a game ended from the pause menu also left a score but didn't count toward the streak.",
  };
  if (unread.length) answer.couldNotRead = unread;
  if (listed.total !== undefined && listed.total > listed.list.length) {
    answer.olderDays = `Unity counts ${listed.total} archived days but listed ${listed.list.length}; the oldest can't be read.`;
  }
  if (next < days.length) {
    answer.unfinished = slowDown
      ? `Unity asked to slow down. Wait a minute, then run it again with startDay ${next}.`
      : `Read ${next - startDay} days before the time ran short. Run it again with startDay ${next} for older days.`;
  }
  logger.info(answer.result);
  return answer;
};

// The player's ID, their whole leaderboard name ("Addi#3310"), or the part before the # ("Addi"), in any letter case.
function fits(entry, wanted) {
  if (entry.playerId === wanted) return true;
  const name = String(entry.playerName || "").toLowerCase();
  const want = wanted.toLowerCase();
  return name !== "" && (name === want || name.split("#")[0] === want);
}

function describeDay(f) {
  const e = f.entry;
  let out = `${f.label}: ${fmt(Number(e.score))}`;
  if (typeof e.rank === "number") out += `, place ${e.rank + 1}${typeof f.of === "number" ? ` of ${f.of}` : ""}`;
  return out;
}

async function versions(api, projectId) {
  // The docs don't give the largest number of versions one request may ask for, so step down if Unity refuses.
  let refusal;
  for (const limit of [1000, 100]) {
    try {
      const { data } = await api.getLeaderboardVersions(projectId, DAILY, limit);
      return { list: data.results || [], total: data.totalArchivedVersions };
    } catch (e) {
      if (statusOf(e) !== 400) throw e;
      refusal = e;
    }
  }
  throw refusal;
}

async function readAll(fetchPage) {
  const entries = [];
  for (;;) {
    const { data } = await fetchPage(entries.length);
    const page = data.results || [];
    entries.push(...page);
    const total = typeof data.total === "number" ? data.total : undefined;
    if (page.length === 0 || (total !== undefined ? entries.length >= total : page.length < PAGE)) {
      return { entries, total: total === undefined ? entries.length : total };
    }
  }
}

async function step(what, promise) {
  try {
    return await promise;
  } catch (e) {
    const hint = statusOf(e) === 429 ? " Unity asked to slow down: wait a minute and run it again." : "";
    throw new Error(`Couldn't ${what}: ${describe(e)}.${hint}`);
  }
}

function latestEnd(list) {
  const ends = list.map((v) => toDate(v.end)).filter((d) => d !== null);
  return ends.length ? new Date(Math.max(...ends.map((d) => d.getTime()))) : null;
}

function toDate(s) {
  const d = s ? new Date(s) : null;
  return d && !isNaN(d.getTime()) ? d : null;
}

function time(d) {
  return (d.start || d.end || new Date(0)).getTime();
}

function dayLabel(d) {
  if (d.id === null) return "today";
  return d.start ? d.start.toISOString().slice(0, 10) : `archived day ${d.id}`;
}

function fmt(n) {
  return Number.isFinite(n) ? Math.round(n).toLocaleString("en-US") : "?";
}

function statusOf(e) {
  return e && e.response ? e.response.status : undefined;
}

function describe(e) {
  const status = statusOf(e);
  const detail = e && e.response && e.response.data ? (e.response.data.detail || e.response.data.title) : undefined;
  return [status, detail || (e && e.message)].filter(Boolean).join(" ");
}
