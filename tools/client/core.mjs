// core.mjs — facade re-exporting UnityLab client submodules and wiring late-bound lab/shared hooks.
import {
  sessionFor, noLabError, storeFor, beforeCall, currentSession, labStore, tryApplyNow, readState, writeState, remapCtx, sessionDaemonSpec,
  registerProcess, checkEditorLimit, roleOf, labEntryOfLab, finalizeJunction,
} from '../lab.mjs';
import {
  withSharedTurn, markSharedTurnEnteredPlay, callNeedsExclusiveTurn,
  describeUnityBusy, recordSessionSources, markCompiledClean, saveCompileErrorsState, activeCompileErrors, classifyCompileErrors,
  sharedSessionId, isExplicitSession,
} from '../shared.mjs';
import { registerBridgeHooks } from './session-context.mjs';

registerBridgeHooks({
  storeFor,
  beforeCall,
  sessionFor,
  noLabError,
  currentSession,
  labStore,
  tryApplyNow,
  readState,
  writeState,
  remapCtx,
  sessionDaemonSpec,
  registerProcess,
  checkEditorLimit,
  roleOf,
  labEntryOfLab,
  finalizeJunction,
  withSharedTurn,
  markSharedTurnEnteredPlay,
  callNeedsExclusiveTurn,
  describeUnityBusy,
  recordSessionSources,
  markCompiledClean,
  saveCompileErrorsState,
  activeCompileErrors,
  classifyCompileErrors,
  sharedSessionId,
  isExplicitSession,
});

export {
  ROOT, INSTALLS, isRepoInstall, sleep, readJson, norm, realNorm, realDirKey, isUnityProject,
  dataDir, installDir, ensureDataDirOwner, WORKER_FILE, workerInfo, mppmClone, noEvalFlag,
  shotPath, DEFAULT_KEEP_PLAY_MINUTES, autoRunning,
} from './session-context.mjs';

export {
  isBridgeKnownAlive, isBridgePidAlive, hasCap, workingProject, lastResolvedProject,
  unityExe, unityRunning, unityDialogs, unityPids, stallThresholds, unityLogTail,
  stallMs, withLogTail,
} from './bridge-discovery.mjs';

export {
  PROBE_CMDS, newRequestId, call, status, waitStatus, waitStatusOrBridge, waitPlaying,
  runCmd, peekUnity, explainBlocked, reclaimStopPlay, clearPlayOwner, clearKeptPlay,
  waitEditorIdle, evalStatus, idle, markKeptPlay, hasKeptPlay, getActivePlayOwner,
  isSamePlayOwnerSession, resolveKeepPlayMinutes, setKeptPlayLease, waitForPngFile, note,
} from './bridge-rpc.mjs';

export {
  dotnetFor, missingHotPatchMessage, isUnityLockHeld, kickBackgroundWarm, acquireLaunchLock,
  unityUp, unityDown, resolveProject, rememberHotToken, hotPost, hotCtx, hotDaemon, hotWarm,
  withEditorTurn, sharedQueueStatus, sharedRelease,
} from './project-lifecycle.mjs';

export {
  evaluate, evalCompile, evalRun, awaitHotSnapshot, flushHotSnapshots, settleBackgroundCompile,
  lastReloadProfile, compile, settleFirst, getLastApplied, setLastApplied, clearLastApplied,
} from './compile-flow.mjs';

export {
  reloadAssets, autoApply, stopAutoApply,
} from './asset-flow.mjs';
