// UGS Cloud Code Script: CopyDailyScore
// Copies a player's daily score to the weekly and all-time leaderboards, on Unity's servers.
//
// Runs from a Trigger, not from the game: every score that lands on daily_highs also goes to weekly_highs and
// all_time_highs, so one send from the phone is enough even if its own sends to those two boards never get through
// (for example the game closed straight after the game over). The game still sends to all three boards itself;
// this is the backup. Both boards keep each player's best, so a copy that's lower, repeated, or late changes nothing.
//
// Trigger (Unity Dashboard > Triggers > New trigger):
//   Name:   copy-daily-score
//   Event:  Leaderboards, score submitted (com.unity.services.leaderboards.score-submitted.v1)
//   Filter: leaderboardId equals daily_highs   <- required: the copies submit to the other two boards, and without
//                                                 the filter they could start the trigger again
//   Action: Cloud Code, script CopyDailyScore
//
// Parameters (declare them on the script in the Dashboard; the trigger fills them from the event):
//   playerId      (String)  - the player whose score was submitted
//   leaderboardId (String)  - the board it was submitted to; anything but daily_highs is ignored
//   score         (Numeric) - the player's score as the daily board stores it (their best today)
//
// A trigger runs as the project, not as a player, so this uses the service token (the SDK's default) and takes the
// player from the event. Unity doesn't retry a script that throws; failures show in the Cloud Code logs.

const { LeaderboardsApi } = require("@unity-services/leaderboards-2.0");

const SOURCE_BOARD = "daily_highs";
const TARGET_BOARDS = ["weekly_highs", "all_time_highs"];

module.exports = async ({ params, context, logger }) => {
  const playerId = typeof params.playerId === "string" ? params.playerId.trim() : "";
  const leaderboardId = typeof params.leaderboardId === "string" ? params.leaderboardId.trim() : "";
  const score = Number(params.score);

  if (!leaderboardId || !playerId || !Number.isFinite(score) || score < 0) {
    // Usually means the trigger's values didn't reach the parameters: check they're declared on the script.
    logger.warning(`CopyDailyScore: skipped an event without a usable board, player or score ` +
      `(board "${leaderboardId}", player "${playerId}", score ${params.score})`);
    return;
  }
  if (leaderboardId !== SOURCE_BOARD) return; // a backstop for the trigger's filter

  const api = new LeaderboardsApi(context);
  const results = await Promise.allSettled(
    TARGET_BOARDS.map((board) => api.addLeaderboardPlayerScore(context.projectId, board, playerId, { score }))
  );

  const failed = [];
  results.forEach((result, i) => {
    if (result.status === "rejected") {
      const err = result.reason;
      const detail = err && err.response ? `${err.response.status} ${JSON.stringify(err.response.data)}` : String(err);
      failed.push(TARGET_BOARDS[i]);
      logger.error(`CopyDailyScore: ${TARGET_BOARDS[i]} didn't take ${score} for ${playerId}: ${detail}`);
    }
  });

  if (failed.length > 0) throw new Error(`Copy failed for ${failed.join(", ")}`);
  logger.info(`CopyDailyScore: ${score} for ${playerId} copied to ${TARGET_BOARDS.join(" and ")}`);
};
