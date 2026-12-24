// client.mjs — public facade re-exporting UnityLab client modules from tools/client/*.mjs.
export {
  ROOT, INSTALLS, isRepoInstall, dotnetFor, sleep, readJson, norm, isUnityProject,
  withEditorTurn, sharedQueueStatus, sharedRelease, ensureDataDirOwner, call,
  WORKER_FILE, workerInfo, dataDir, installDir, isBridgeKnownAlive, isBridgePidAlive, mppmClone,
  noEvalFlag, hasCap, PROBE_CMDS, newRequestId, status, workingProject,
  lastResolvedProject, resolveProject, unityExe, unityRunning, unityDialogs,
  unityPids, stallThresholds, unityLogTail, peekUnity, explainBlocked,
  isUnityLockHeld, kickBackgroundWarm, acquireLaunchLock, unityUp, unityDown,
  evaluate, evalCompile, evalRun, waitStatus, waitStatusOrBridge, waitPlaying,
  shotPath, DEFAULT_KEEP_PLAY_MINUTES, clearPlayOwner, clearKeptPlay, runCmd,
  rememberHotToken, hotPost, hotCtx, hotDaemon, hotWarm, awaitHotSnapshot,
  flushHotSnapshots, settleBackgroundCompile, lastReloadProfile, compile,
  reloadAssets, autoApply, stopAutoApply,
} from './client/core.mjs';

export {
  EVAL_QUOTE_HINT, repairShellQuotes, escapeLiteralNewlines, formatKeepDuration,
  SCENARIO_ACTIONS, testSummary, watchSummary, traceSummary, inputSummary,
  hitSummary, shotSummary, timeSummary, uiSummary, profileSummary, checkSummary,
  setSummary, editSummary, emptyLogsNote, fileSha, replaceMissHint,
  scenarioSummary, demangle, codeContext, readableStack, compileSummary,
  assetLines, reloadSummary, staleLive, lockedCopyOnly, codeIntelSummary,
} from './client/formatters.mjs';

export {
  runTests, watchValues, traceMethod,
} from './client/watch-trace.mjs';

export {
  input, timeControl, hitTest, takeShot, probeProject, uiSnapshot, profile,
  checkRefs, compileChecked, editWithAutoCompile, codeIntel, spatialAudit,
  flightRecorder, verifySuite,
} from './client/inspect.mjs';

export {
  scenario,
} from './client/scenario.mjs';
