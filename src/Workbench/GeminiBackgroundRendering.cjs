'use strict';

// Use this same file as Node --require and PLAYWRIGHT_MCP_INIT_PAGE (or --init-page).
// This adapter is pinned to the installed transport; it never opens a connection.
const path = require('node:path');
const fs = require('node:fs');
const CORE_VERSION = '1.66.0-alpha-2026-11-18';
const MCP_VERSION = '0.0.86';
const INSTALLED = Symbol.for('DailyWorkDesk.GeminiRenderingAdapter');

function relaySocket(socket) {
  if (typeof socket.url !== 'string' || socket._isServer) return false;
  try {
    const url = new URL(socket.url);
    return url.protocol === 'ws:' && ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname) &&
      !url.username && !url.password && !url.search && !url.hash &&
      /^\/cdp\/[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(url.pathname);
  } catch { return false; }
}

function validTarget(target) {
  if (typeof target !== 'string') return false;
  try {
    const url = new URL(target);
    return url.origin === 'https://gemini.google.com' && !url.username && !url.password &&
      !url.search && !url.hash && /^\/app\/[a-zA-Z0-9_-]+\/?$/.test(url.pathname) && url.href === target;
  } catch { return false; }
}

function createAdapter(WebSocket, {timeoutMs = 5000} = {}) {
  if (WebSocket.prototype[INSTALLED]) return WebSocket.prototype[INSTALLED];
  const emit = WebSocket.prototype.emit;
  const send = WebSocket.prototype.send;
  const sockets = new Set();
  const states = new WeakMap();
  const owners = new Map();

  function invalidate(state, sessionId, reason) {
    const mapping = state.sessions.get(sessionId);
    state.sessions.delete(sessionId);
    if (mapping) mapping.valid = false;
    for (const owner of owners.values()) {
      if (mapping && owner.mapping.state === state && owner.mapping.attachment === mapping.attachment)
        owner.lost = reason;
    }
    for (const [id, pending] of state.pending) {
      if (pending.sessionId !== sessionId) continue;
      clearTimeout(pending.timer);
      state.pending.delete(id);
      pending.reject(new Error(reason));
    }
  }

  function stateFor(socket) {
    if (!relaySocket(socket)) return null;
    let state = states.get(socket);
    if (!state) {
      state = {socket, sessions: new Map(), pending: new Map(), nextId: -1, closed: false, conflict: false};
      states.set(socket, state);
      sockets.add(state);
    }
    return state;
  }

  function observe(state, frame) {
    if (!frame || typeof frame !== 'object') return false;
    // A contiguous negative range retains late-response recognition with constant memory.
    if (Number.isSafeInteger(frame.id) && frame.id < 0 && frame.id > state.nextId) {
      const pending = state.pending.get(frame.id);
      if (pending) {
        clearTimeout(pending.timer);
        state.pending.delete(frame.id);
        const rejectUncertain = message => {
          const error = new Error(message);error.code = 'DWD_RENDER_ACK_UNCERTAIN';pending.reject(error);
        };
        // The pinned relay echoes the request sessionId in both success and error replies.
        if (frame.sessionId !== pending.sessionId) rejectUncertain('Bound rendering CDP response session mismatch');
        else if (frame.error) pending.reject(new Error('Bound rendering CDP command failed'));
        else if (Object.hasOwn(frame, 'result')) pending.resolve();
        else rejectUncertain('Bound rendering CDP response was invalid');
      }
      return true;
    }
    const params = frame.params || {};
    if (frame.method === 'Target.attachedToTarget' && !frame.sessionId &&
        /^pw-tab-[1-9][0-9]*$/.test(params.sessionId || '') && params.targetInfo?.type === 'page' &&
        typeof params.targetInfo.targetId === 'string' && params.targetInfo.targetId.length > 0) {
      invalidate(state, params.sessionId, 'Bound rendering session replaced');
      state.sessions.set(params.sessionId, {state, sessionId: params.sessionId,
        targetId: params.targetInfo.targetId, url: params.targetInfo.url, attachment: Symbol('attached page'), valid: true});
    } else if (frame.method === 'Target.detachedFromTarget') {
      invalidate(state, params.sessionId, 'Bound rendering session detached');
    } else if (frame.method === 'Target.targetDestroyed' || frame.method === 'Target.targetInfoChanged') {
      for (const mapping of [...state.sessions.values()]) {
        const info = params.targetInfo;
        if (mapping.targetId !== (info?.targetId || params.targetId)) continue;
        if (!info || info.url !== mapping.url || info.type !== 'page') {
          invalidate(state, mapping.sessionId, 'Bound rendering target changed');
          if (info?.type === 'page') state.sessions.set(mapping.sessionId, {...mapping, url: info.url, valid: true});
        }
      }
    } else if ((frame.method === 'Page.frameNavigated' && !params.frame?.parentId) ||
               frame.method === 'Page.navigatedWithinDocument') {
      const mapping = state.sessions.get(frame.sessionId);
      invalidate(state, frame.sessionId, 'Bound rendering page navigated');
      if (mapping) state.sessions.set(frame.sessionId, {...mapping, url: params.frame?.url || params.url, valid: true});
    }
    return false;
  }

  WebSocket.prototype.emit = function(event, ...args) {
    const state = stateFor(this);
    if (state && event === 'message') {
      let frame;
      try { frame = JSON.parse(typeof args[0] === 'string' ? args[0] : args[0].toString()); }
      catch { return emit.call(this, event, ...args); }
      if (observe(state, frame)) return true;
    } else if (state && event === 'close') {
      state.closed = true;
      for (const id of [...state.sessions.keys()]) invalidate(state, id, 'Bound rendering connection closed');
      sockets.delete(state);
    }
    return emit.call(this, event, ...args);
  };

  WebSocket.prototype.send = function(data, ...args) {
    const state = stateFor(this);
    if (state) {
      let frame;
      try { frame = JSON.parse(typeof data === 'string' ? data : data.toString()); } catch {}
      // Playwright's pinned transport uses increasing positive IDs. Never share its ID range.
      if (Number.isInteger(frame?.id) && frame.id < 0) {
        state.conflict = true;
        for (const id of [...state.sessions.keys()]) invalidate(state, id, 'Bound rendering request ID conflict');
      }
    }
    return send.call(this, data, ...args);
  };

  function command(mapping, enabled) {
    const state = mapping.state;
    if (!mapping.valid || state.closed || state.conflict || state.socket.readyState !== 1)
      return Promise.reject(new Error('Bound rendering connection unavailable'));
    const id = state.nextId--;
    if (!Number.isSafeInteger(id)) return Promise.reject(new Error('Bound rendering request IDs exhausted'));
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        state.pending.delete(id);
        const error = new Error('Bound rendering command timed out');
        error.code = 'DWD_RENDER_TIMEOUT';
        reject(error);
      }, timeoutMs);
      state.pending.set(id, {resolve, reject, timer, sessionId: mapping.sessionId});
      try {
        send.call(state.socket, JSON.stringify({id, sessionId: mapping.sessionId,
          method: 'Emulation.setFocusEmulationEnabled', params: {enabled}}), error => {
          if (!error || !state.pending.has(id)) return;
          clearTimeout(timer);state.pending.delete(id);
          reject(new Error('Bound rendering command could not be sent'));
        });
      } catch {
        clearTimeout(timer);state.pending.delete(id);
        reject(new Error('Bound rendering command could not be sent'));
      }
    });
  }

  function pageMatches(page, target) {
    const matches = page.context().pages().filter(candidate => candidate.url() === target);
    return page.url() === target && matches.length === 1 && matches[0] === page;
  }

  async function releaseOwner(token, owner) {
    if (owner.cleanupAttempted) throw new Error(owner.cleanupError || 'Bound rendering cleanup already pending');
    owner.cleanupAttempted = true;
    owner.busy = true;
    try {
      const original = owner.mapping;
      const current = original.state.sessions.get(original.sessionId);
      // Navigation changes URL, not the existing debugging attachment. Only false
      // may cross that boundary, and only on this exact original attachment.
      if (!current || current.state !== original.state || current.sessionId !== original.sessionId ||
          current.targetId !== original.targetId || current.attachment !== original.attachment ||
          !current.valid || original.state.closed || original.state.conflict || original.state.socket.readyState !== 1)
        throw new Error('Bound rendering original session lost; cleanup not confirmed');
      await command(current, false);
      owners.delete(token);
      return 'DWD_RENDER_RELEASED';
    } catch (error) {
      owner.cleanupError = error.message;
      throw error;
    } finally { owner.busy = false; }
  }

  async function setRendering(page, {target, token, enabled}) {
    if (!validTarget(target) || !/^[0-9a-f]{32}$/.test(token || '') || typeof enabled !== 'boolean')
      throw new Error('Invalid bound rendering request');
    let owner = owners.get(token);
    if (!enabled) {
      if (!owner) return 'DWD_RENDER_RELEASED';
      if (owner.page !== page || owner.target !== target) throw new Error('Bound rendering token belongs to another page');
      if (owner.busy) throw new Error('Bound rendering operation still pending');
      return releaseOwner(token, owner);
    }
    if (!pageMatches(page, target)) throw new Error('Bound rendering page is not unique');
    if (owner) {
      if (owner.page === page && owner.target === target && !owner.lost && !owner.busy && !owner.cleanupAttempted && owner.mapping.valid)
        return 'DWD_RENDER_ENABLED';
      throw new Error('Bound rendering token is already in use');
    }
    const matches = [...sockets].flatMap(state => [...state.sessions.values()])
      .filter(mapping => mapping.valid && mapping.url === target && !mapping.state.closed && !mapping.state.conflict);
    if (matches.length !== 1) throw new Error('Existing bound rendering session is not unique or unavailable');
    const mapping = matches[0];
    if ([...owners.values()].some(active => active.mapping.state === mapping.state &&
        active.mapping.attachment === mapping.attachment)) throw new Error('Bound rendering session already owned');
    owner = {page, target, mapping, busy: true, lost: null};
    owners.set(token, owner);
    try {
      await command(mapping, true);
      if (owner.lost || !mapping.valid || !pageMatches(page, target)) throw new Error('Bound rendering page changed during activation');
      owner.busy = false;
      return 'DWD_RENDER_ENABLED';
    } catch (error) {
      // An unacknowledged enable may have reached Chrome. Release once on the same
      // attachment, including navigation. A reattachment can never inherit cleanup.
      owner.busy = false;
      if (error.code === 'DWD_RENDER_TIMEOUT' || error.code === 'DWD_RENDER_ACK_UNCERTAIN' || owner.lost) {
        try { await releaseOwner(token, owner); } catch { error.cleanupFailed = true; }
      } else owners.delete(token);
      throw error;
    }
  }
  const adapter = {setRendering};
  Object.defineProperty(WebSocket.prototype, INSTALLED, {value: adapter});
  return adapter;
}

let installed;
let unavailable;
const initializedContexts = new WeakSet();
function install(coreRoot) {
  if (installed) return installed;
  let root = coreRoot || process.env.DWD_PLAYWRIGHT_CORE_ROOT;
  if (!root) {
    const cliDirectory = path.dirname(path.resolve(process.argv[1] || '.'));
    const mcpPackage = require.resolve('@playwright/mcp/package.json', {paths: [cliDirectory]});
    if (JSON.parse(fs.readFileSync(mcpPackage, 'utf8')).version !== MCP_VERSION)
      throw new Error('Unsupported Playwright MCP version for rendering adapter');
    root = path.dirname(require.resolve('playwright-core/package.json', {paths: [cliDirectory]}));
  }
  if (JSON.parse(fs.readFileSync(path.join(root, 'package.json'), 'utf8')).version !== CORE_VERSION)
    throw new Error('Unsupported Playwright core version for rendering adapter');
  const WebSocket = require(path.join(root, 'lib', 'utilsBundle.js')).ws;
  if (typeof WebSocket !== 'function' || typeof WebSocket.prototype.send !== 'function' || typeof WebSocket.prototype.emit !== 'function')
    throw new Error('Installed Playwright WebSocket transport is unavailable');
  installed = createAdapter(WebSocket);
  return installed;
}

function optionalInstall() {
  if (installed || unavailable) return installed;
  try { return install(); }
  catch { unavailable = 'Pinned Playwright rendering adapter is unavailable; ordinary browser operations remain enabled'; }
  return null;
}

module.exports = {install, createAdapter, CORE_VERSION, MCP_VERSION,
  default: async ({page}) => {
    const adapter = installed || optionalInstall();
    const attachPage = candidate => {
      if (Object.hasOwn(candidate, 'dwdSetBoundRendering')) return;
      Object.defineProperty(candidate, 'dwdSetBoundRendering', {value: request => {
        if (!adapter) return Promise.resolve('DWD_RENDER_UNAVAILABLE');
        return adapter.setRendering(candidate, request);
      }});
    };
    // MCP awaits only its selected Tab's init. Install on every existing Page
    // synchronously so a background bound Page does not race another init hook.
    const context = page.context();
    for (const existing of context.pages()) attachPage(existing);
    attachPage(page);
    if (!initializedContexts.has(context)) {
      initializedContexts.add(context);
      context.on('page', attachPage);
    }
    const previous = process.env.DWD_RENDERING_PREVIOUS_INIT_PAGE;
    if (previous && fs.existsSync(previous) && fs.realpathSync(previous) !== fs.realpathSync(__filename)) {
      const hook = require(previous).default;
      if (typeof hook !== 'function') throw new Error('Previous Playwright init-page hook is invalid');
      await hook({page});
    }
  }};
if (module.parent?.id === 'internal/preload') optionalInstall();
