// UGS Cloud Code Script: RepairLeaderboards
// One-off repair: adds daily scores that never reached the weekly or all-time leaderboards.
//
// Before the copy-daily-score trigger went live (2026-12-18), a game closed straight after the game over could leave
// its score on daily_highs only. Unity keeps archived copies of past days, so this reads today's daily board and the
// archived days, finds each player's best, and raises their weekly or all-time entry wherever it's missing or lower.
// It never lowers a score, and a second run over the same days finds nothing left to do.
//
// Run it by hand: Dashboard > Cloud Code > Scripts > RepairLeaderboards > Run Code. Save it but don't publish it, so
// no player can call it, and delete it once the repair is done.
//
// Parameters (declare them on the script in the Dashboard; none of them required):
//   apply     (Boolean) - false or empty: only list the changes. true: write them.
//   startDay  (Numeric) - where to carry on: 0 or empty is today, 1 yesterday, and so on. Cloud Code stops a script
//                         after 15 seconds, so a run reads as many days as fit and its answer says what to enter next.
//   maxWrites (Numeric) - stop after this many writes; 0 or empty means no limit. Use 1 the first time, then check
//                         how that entry looks in the game before writing the rest.
//
// Weekly only takes days that began with this week's reset or after it (within SAME_RESET_MS, as Unity resets late);
// an older day is left off, as its score is from last week. All-time takes every day Unity still keeps.

const { LeaderboardsApi } = require("@unity-services/leaderboards-2.0");

const DAILY = "daily_highs";
const WEEKLY = "weekly_highs";
const ALL_TIME = "all_time_highs";
const BOARD_NAMES = { [WEEKLY]: "weekly", [ALL_TIME]: "all-time" };
const PAGE = 1000;              // entries per request
const PARALLEL = 4;             // requests at once
const STOP_READING_MS = 7000;   // leaves time to write and answer inside Cloud Code's 15 s
const STOP_WRITING_MS = 12500;
// Both boards are scheduled to reset at midnight UTC, but Unity carries a reset out a few minutes late (up to 15 seen),
// and not equally late for each board. A daily reset this close to the weekly one counts as the same midnight.
const SAME_RESET_MS = 30 * 60 * 1000;

module.exports = async ({ params, context, logger }) => {
  const started = Date.now();
  const elapsed = () => Date.now() - started;
  const apply = params.apply === true || params.apply === "true";
  const startDay = Math.max(0, Math.floor(Number(params.startDay) || 0));
  const maxWrites = Math.max(0, Math.floor(Number(params.maxWrites) || 0));
  const projectId = context.projectId;
  const api = new LeaderboardsApi(context);

  // Every day Unity has, newest first: 0 is today (the live daily board), then the archived days.
  const [daily, weekly, weekNow, everNow] = await Promise.all([
    step("list the archived days", versions(api, projectId, DAILY)),
    step("find this week's reset", versions(api, projectId, WEEKLY)),
    step("read the weekly board", readAll((offset) => api.getLeaderboardScores(projectId, WEEKLY, false, offset, PAGE))),
    step("read the all-time board", readAll((offset) => api.getLeaderboardScores(projectId, ALL_TIME, false, offset, PAGE))),
  ]);
  const weekStart = latestEnd(weekly.list);
  const archived = daily.list
    .map((v) => ({ id: v.id, start: toDate(v.start), end: toDate(v.end) }))
    .sort((a, b) => time(b) - time(a));
  const days = [{ id: null, start: latestEnd(daily.list), end: null }].concat(archived);
  const boardNow = { [WEEKLY]: scoresById(weekNow.entries), [ALL_TIME]: scoresById(everNow.entries) };

  // Read days until the time runs short, keeping each player's best.
  const best = { [WEEKLY]: new Map(), [ALL_TIME]: new Map() };
  const perDay = [];
  let next = startDay;
  let slowDown = false;
  while (next < days.length && elapsed() < STOP_READING_MS) {
    const batch = days.slice(next, next + PARALLEL);
    const results = await Promise.allSettled(batch.map((d) => readAll((offset) => d.id === null
      ? api.getLeaderboardScores(projectId, DAILY, false, offset, PAGE)
      : api.getLeaderboardVersionScores(projectId, DAILY, d.id, false, offset, PAGE))));
    if (results.some((r) => r.status === "rejected" && statusOf(r.reason) === 429)) { slowDown = true; break; }
    results.forEach((r, i) => {
      const d = batch[i];
      const label = dayLabel(d);
      if (r.status === "rejected") { perDay.push(`${label}: couldn't read it (${describe(r.reason)})`); return; }
      const inWeek = weekStart === null || (d.start !== null && d.start.getTime() >= weekStart.getTime() - SAME_RESET_MS);
      const { entries, total } = r.value;
      perDay.push(`${label}: ${entries.length}${total > entries.length ? ` of ${total}` : ""} players` +
        (inWeek ? "" : ", all-time only"));
      for (const e of entries) {
        keepBest(best[ALL_TIME], e, label);
        if (inWeek) keepBest(best[WEEKLY], e, label);
      }
    });
    next += batch.length;
  }

  // Wherever a board is missing a player's best, or holds less.
  const plan = [];
  for (const board of [WEEKLY, ALL_TIME]) {
    for (const [playerId, b] of best[board]) {
      const have = boardNow[board].get(playerId);
      if (have === undefined || have < b.score) plan.push({ board, playerId, name: b.name, day: b.day, score: b.score, have });
    }
  }
  plan.sort((a, b) => b.score - a.score);

  // Write, highest scores first.
  let attempted = 0;
  let stoppedBy = null;
  while (apply && attempted < plan.length) {
    if (maxWrites && attempted >= maxWrites) { stoppedBy = "maxWrites"; break; }
    if (elapsed() > STOP_WRITING_MS) { stoppedBy = "time"; break; }
    const batch = plan.slice(attempted, attempted + (maxWrites ? Math.min(PARALLEL, maxWrites - attempted) : PARALLEL));
    const results = await Promise.allSettled(batch.map((p) =>
      api.addLeaderboardPlayerScore(projectId, p.board, p.playerId, { score: p.score })));
    results.forEach((r, i) => {
      const p = batch[i];
      if (r.status === "fulfilled") {
        p.written = true;
        p.shownAs = r.value && r.value.data ? r.value.data.playerName : undefined;
      } else {
        p.error = describe(r.reason);
        logger.error(`RepairLeaderboards: ${p.board} didn't take ${p.score} for ${p.playerId}: ${p.error}`);
      }
    });
    attempted += batch.length;
    if (results.some((r) => r.status === "rejected" && statusOf(r.reason) === 429)) { stoppedBy = "slowDown"; break; }
  }

  const written = plan.filter((p) => p.written).length;
  const failed = plan.filter((p) => p.error).length;
  const unwritten = apply && plan.some((p) => !p.written);
  const range = next > startDay
    ? `${dayLabel(days[startDay])} back to ${dayLabel(days[next - 1])} (days ${startDay} to ${next - 1} of ${days.length - 1})`
    : "none";

  let nextStep;
  if (slowDown && next === startDay) nextStep = `Unity asked to slow down. Wait a minute, then run again with startDay = ${startDay}.`;
  else if (unwritten) nextStep = `Some changes aren't written yet${stoppedBy === "maxWrites" ? "" : failed ? " or failed" : ""}. ` +
    `Run again with startDay = ${startDay}${stoppedBy === "slowDown" ? " after a minute" : ""}; what's already written won't be repeated.`;
  else if (next < days.length) nextStep = `Run again with startDay = ${next} for older days${apply ? "" : " (still a dry run)"}.`;
  else nextStep = apply || plan.length === 0 ? "Done: every day Unity keeps has been checked."
    : "Every day has been checked. To write, run from startDay = 0 again with apply = true.";

  logger.info(`RepairLeaderboards: ${apply ? "apply" : "dry run"}, days ${range}, ${plan.length} change(s), ${written} written, ${failed} failed`);
  return {
    mode: apply ? "apply" : "dry run, nothing written",
    daysRead: range,
    resets: [
      `daily: the last three began ${days.slice(0, 3).map((d) => (d.start ? d.start.toISOString() : "?")).join(", ")}; next ${daily.nextReset || "not scheduled"}`,
      `weekly: this week began ${weekStart ? weekStart.toISOString() : "never (no reset yet)"}; next ${weekly.nextReset || "not scheduled"}`,
    ],
    archivedDays: daily.total !== undefined && daily.total > daily.list.length
      ? `Unity counts ${daily.total} archived days but listed ${daily.list.length}; the oldest ones can't be read`
      : daily.list.length,
    perDay,
    changes: plan.length ? plan.map(line) : ["none: the weekly and all-time boards already hold every score from these days"],
    written,
    failed,
    nextStep,
  };
};

function line(p) {
  const was = p.have === undefined ? "missing" : fmt(p.have);
  let out = `${BOARD_NAMES[p.board]}: ${p.name || "(no name)"} (…${p.playerId.slice(-6)}) ${was} -> ${fmt(p.score)}, from ${p.day}`;
  if (p.written) out += `; written, shows as "${p.shownAs || "(no name)"}"`;
  else if (p.error) out += `; FAILED: ${p.error}`;
  return out;
}

async function versions(api, projectId, board) {
  // The docs don't give the largest number of versions one request may ask for, so step down if Unity refuses.
  let refusal;
  for (const limit of [1000, 100]) {
    try {
      const { data } = await api.getLeaderboardVersions(projectId, board, limit);
      return { list: data.results || [], total: data.totalArchivedVersions, nextReset: data.nextReset };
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

function keepBest(map, e, day) {
  const score = Number(e.score);
  const had = map.get(e.playerId);
  if (Number.isFinite(score) && (!had || score > had.score)) map.set(e.playerId, { score, name: e.playerName, day });
}

function scoresById(entries) {
  return new Map(entries.map((e) => [e.playerId, Number(e.score)]));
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
  return Math.round(n).toLocaleString("en-US");
}

function statusOf(e) {
  return e && e.response ? e.response.status : undefined;
}

function describe(e) {
  if (e && e.response) return `${e.response.status} ${JSON.stringify(e.response.data).slice(0, 300)}`;
  return String(e && e.message ? e.message : e);
}
