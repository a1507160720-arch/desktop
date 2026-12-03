import base64
import json
import mimetypes
import os
import re
import subprocess
import sys
import time
import tempfile
from uuid import uuid4
import shutil
from collections import defaultdict
from pathlib import Path
from queue import Empty, Queue
from threading import Thread
from urllib.parse import quote, urlsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener

try:
    import tomllib
except ImportError:
    import toml as tomllib


EXTRACT = r"""(nativeTurns = false) => {
  function clean(n, markdown=false) {
    const copy=n.cloneNode(true);
    copy.querySelectorAll('button,svg,mat-icon,style,script,.sr-only,[aria-hidden=true],[role=button],.ds-think,[data-testid="reasoning"],[data-testid="thinking"]').forEach(x=>x.remove());
    if(markdown){
      const escapeLabel=text=>text.replace(/[\\\[\]]/g,'\\$&');
      copy.querySelectorAll('a[href]').forEach(x=>{
        let url;
        try { url=new URL(x.getAttribute('href'),location.href); } catch(err) { return; }
        const label=x.textContent.trim();
        if(label && /^(?:https?:)$/.test(url.protocol) && !url.username && !url.password)
          x.replaceWith('['+escapeLabel(label)+'](<'+url.href.replace(/>/g,'%3E')+'>)');
      });
      copy.querySelectorAll('h1,h2,h3,h4,h5,h6').forEach(x=>{
        x.before('\n\n'+'#'.repeat(Number(x.tagName[1]))+' ');
        x.after('\n\n');
      });
      copy.querySelectorAll('table').forEach(x=>{
        const rows=[...x.rows].map(row=>[...row.cells].map(cell=>
          cell.textContent.trim().replace(/\|/g,'\\|').replace(/\s+/g,' ')));
        if(rows.length) rows.splice(1,0,rows[0].map(()=> '---'));
        x.replaceWith('\n\n'+rows.map(row=>'| '+row.join(' | ')+' |').join('\n')+'\n\n');
      });
      copy.querySelectorAll('pre').forEach(x=>{
        const code=x.textContent;
        const fence='`'.repeat(Math.max(3,...(code.match(/`+/g)||[]).map(run=>run.length+1)));
        x.replaceWith('\n\n'+fence+'\n'+code.replace(/\n$/,'')+'\n'+fence+'\n\n');
      });
      function listText(list, indent){
        const start=Number(list.getAttribute('start') || '1');
        return [...list.children].filter(item=>item.tagName==='LI').map((item,i)=>{
          const copy=item.cloneNode(true);
          const nested=[...copy.querySelectorAll('ol,ul')].filter(child=>!child.parentElement.closest('ol,ul'));
          nested.forEach(child=>child.remove());
          const bullet=list.tagName==='OL'?(start+i)+'. ':'- ';
          const body=copy.textContent.trim().replace(/\s+/g,' ');
          return indent+bullet+body+
            nested.map(child=>'\n'+listText(child,indent+' '.repeat(bullet.length))).join('');
        }).join('\n');
      }
      [...copy.querySelectorAll('ol,ul')].filter(x=>!x.parentElement.closest('ol,ul')).forEach(x=>
        x.replaceWith('\n\n'+listText(x,'')+'\n\n'));
    }
    copy.querySelectorAll('br').forEach(x=>x.replaceWith('\n'));
    copy.querySelectorAll('p,pre,li,blockquote').forEach(x=>{
      x.after(markdown && x.tagName==='P'?'\n\n':'\n');
    });
    return ((markdown ? copy.textContent : copy.innerText || copy.textContent) || '').trim();
  }
  const output=[];
  function append(n, author, renderedText) {
    const text=renderedText ?? clean(n);
    if (!text) return;
    const cell=n.closest('[data-message-id],[data-response-id],[data-query-id]');
    const id=cell && (cell.getAttribute('data-message-id') || cell.getAttribute('data-response-id') || cell.getAttribute('data-query-id'));
    const date=n.querySelector('time[datetime]') || (cell && cell.querySelector('time[datetime]'));
    const recorded=(date && date.getAttribute('datetime')) || (cell && cell.getAttribute('data-created-at')) || null;
    const markdown=author==='用户'?null:clean(n,true);
    output.push({Author:author,Text:text,Markdown:markdown===text?null:markdown,Id:id || null,RecordedAt:recorded});
  }
  const url=location.origin+location.pathname.replace(/\/$/,'');
  let recognized=false;
  let excludedPartial=false;
  let receiptHistorySafe=nativeTurns;
  let receiptUnsafeThrough=-1;
  const partialGeminiReplies={};
  let generation=null;
  if(location.hostname==='gemini.google.com'){
    const running = 'pending-request,[aria-busy=true],[data-is-streaming=true],[data-streaming=true]';
    const stopped = [...document.querySelectorAll('button,[role=button]')].some(b =>
      b.getClientRects().length && /^(?:停止回答|停止生成|停止响应|停止回复|Stop generating|Stop response|Stop)$/i
        .test(b.getAttribute('aria-label') || b.getAttribute('title') || ''));
    const visible = n => n.getClientRects().length && !n.closest('[hidden],[aria-hidden=true]') &&
      !['hidden','collapse'].includes(getComputedStyle(n).visibility);
    const groups = [...document.querySelectorAll('.conversation-container')].filter(visible);
    for (const [index, group] of groups.entries()) {
      const turns = [...group.querySelectorAll('user-query,model-response,dual-model-response')].filter(n =>
        n.closest('.conversation-container') === group && visible(n));
      const users = turns.filter(n => n.tagName === 'USER-QUERY');
      const replies = turns.filter(n => n.tagName !== 'USER-QUERY');
      if (users.length !== 1 || replies.length > 1 || turns[0] !== users[0]) {
        if(turns.length) receiptUnsafeThrough=index;
        continue;
      }
      const query = users[0], prompt = query.querySelector('.query-text');
      if (!prompt || !visible(prompt) || query.closest('pending-request')) {
        receiptUnsafeThrough=index;
        continue;
      }
      // Gemini hides its rendered lines from assistive technology and supplies a separate spoken label.
      // Read the rendered lines in order, including repetitions the user actually typed.
      const spokenOnly = '.cdk-visually-hidden,.screen-reader-user-query-label,.sr-only,.visually-hidden';
      const isPromptText = n => n.getClientRects().length &&
        !n.closest('[hidden],'+spokenOnly) &&
        !['hidden','collapse'].includes(getComputedStyle(n).visibility) && getComputedStyle(n).opacity !== '0';
      const blocks = new Map();
      for (const line of query.querySelectorAll('.query-text-line')) {
        if (!isPromptText(line)) continue;
        const box = line.closest('.query-text') || query;
        if (!blocks.has(box)) blocks.set(box, []);
        // Offscreen turns can have empty innerText until Chrome paints them.
        blocks.get(box).push(line.innerText || clean(line));
      }
      let variants = [...new Set([...blocks.values()].map(lines=>lines.join('\n').trim()).filter(Boolean))];
      if (!blocks.size) {
        const laidOut = [...query.querySelectorAll('.query-text')].filter(n=>isPromptText(n) &&
          ![...n.querySelectorAll('.query-text')].some(isPromptText));
        variants = [...new Set(laidOut.map(n=>{
          const copy = n.cloneNode(true);
          copy.querySelectorAll('[hidden],'+spokenOnly).forEach(child=>child.remove());
          return clean(copy);
        }).filter(Boolean))];
      }
      if (variants.length !== 1) { receiptUnsafeThrough=index; continue; }
      const before = output.length;
      append(prompt, '用户', variants[0]);
      recognized = true;
      const row = output[before];
      row.ReceiptOrdinal=index;
      row.Id = query.getAttribute('data-query-id') || row.Id;
      if (nativeTurns) {
        if (!/^[A-Fa-f0-9]{8,64}$/.test(group.id)) throw Error("Missing native turn ID");
        row.Id = group.id;
        const modern = [...query.querySelectorAll('button.new-file-preview-file[aria-label]')];
        row.AttachmentNames = modern.length ? modern.map(n=>n.getAttribute('aria-label').trim()) :
          [...query.querySelectorAll('[data-file-name],.file-preview .file-name,.file-preview-container .file-name')]
            .map(n => n.getAttribute('data-file-name') || n.innerText.trim()).filter(Boolean);
        row.ImageCount = query.querySelectorAll('user-query-file-preview button.preview-image-button img.preview-image').length;
      }
      if (!replies.length) continue;
      const reply = replies[0];
      const streaming = reply.closest(running) || reply.querySelector(running) ||
        (index === groups.length - 1 && stopped);
      if (reply.tagName === 'DUAL-MODEL-RESPONSE') {
        const panels = [...reply.querySelectorAll('response-selection-panel')].filter(visible);
        const bodies = panels.map(panel => {
          const contents = [...panel.querySelectorAll('message-content')].filter(visible);
          return contents.length === 1 && [...panel.querySelectorAll('button.select-button')]
            .some(button => visible(button) && !button.disabled) ? contents[0] : null;
        });
        if (streaming || bodies.length !== 2 || bodies.some(body => !body || !clean(body))) {
          excludedPartial = true;
          continue;
        }
        const comparison = (markdown) => bodies.map((body, i) =>
          (markdown ? '### ' : '') + 'Gemini 候选回复 ' + (i + 1) + '\n\n' + clean(body, markdown)).join('\n\n');
        output.push({Author:'Gemini',Text:comparison(false),Markdown:comparison(true),
          Id:'dual_'+group.id, PromptIndex:before});
        continue;
      }
      const footer = reply.querySelector('response-footer,message-actions,.response-footer,[data-testid="response-actions"]');
      const nativeBodies = nativeTurns ? [...reply.querySelectorAll('[id^="model-response-message-contentr_"]')].filter(visible) : [];
      const nativeBody = nativeBodies.length === 1 &&
        /^model-response-message-contentr_[A-Fa-f0-9]{8,64}$/.test(nativeBodies[0].id) ? nativeBodies[0] : null;
      const nativeReply = nativeBody?.id.slice('model-response-message-content'.length) || null;
      // A reply can have a leading placeholder separate from its native content node.
      const body = nativeBody || reply.querySelector('message-content,.markdown,.response-content');
      // A body without its completion controls can still be a streaming or aborted draft.
      if (streaming || !body || !visible(body) || !footer || !visible(footer)) {
        excludedPartial = true;
        if (nativeReply) partialGeminiReplies[row.Id] = nativeReply;
        if(index===groups.length-1){
          generation={turn:row.Id,chars:body && visible(body) ? body.innerText.trim().length : 0,
              thinkingChars:[...reply.querySelectorAll('model-thoughts,.thoughts-content,[data-testid="thinking"],[data-testid="reasoning"]')]
                  .filter(visible).reduce((size,node)=>size+(node.innerText||'').trim().length,0),
              streaming:!!streaming,footer:!!(footer && visible(footer))};
        }
        continue;
      }
      append(body, 'Gemini');
      if (output.length === before + 2) {
        const answer = output[output.length-1];
        answer.Id = reply.getAttribute('data-response-id') || answer.Id;
        if (nativeTurns) {
          if (!nativeReply) throw Error("Missing native reply ID");
          answer.Id = nativeReply;
        }
        answer.PromptIndex = before;
      }
    }
  } else if(location.hostname==='chat.deepseek.com'){
    const user='[data-message-author-role="user"],[data-message-role="user"],[data-testid="user-message"],.ds-message-user,.ds-message--user';
    const model='[data-message-author-role="assistant"],[data-message-role="assistant"],[data-testid="assistant-message"],.ds-message-assistant,.ds-message--assistant';
    const wrapper='[data-message-id],.ds-message,[data-testid="chat-message"]';
    const groups=[...document.querySelectorAll(wrapper+','+user+','+model)].filter(n =>
      !n.parentElement?.closest(wrapper+','+user+','+model));
    for(const n of groups){
      if(n.getAttribute('aria-busy')==='true' || n.matches('[data-is-streaming="true"],[data-streaming="true"]')){
        excludedPartial=true;
        continue;
      }
      const own=n.matches(user)?n:n.querySelector(user);
      const assistant=n.matches(model)?n:n.querySelector(model);
      if(own && assistant) continue;
      if(own){ append(own,'用户'); recognized=true; continue; }
      const markdown=n.matches('.ds-markdown')?n:n.querySelector('.ds-markdown');
      if(assistant || markdown) {
        append((assistant && (assistant.querySelector('.ds-markdown') || assistant)) || markdown, 'DeepSeek');
        recognized=true;
        continue;
      }
      const actions=[...n.querySelectorAll('button,[role=button]')];
      if(actions.some(b=>/^(?:编辑|编辑消息|Edit|Edit message)$/i.test(b.getAttribute('aria-label')||b.getAttribute('title')||''))){
        append(n,'用户');
        recognized=true;
      }
    }
  }
  const active=!!document.querySelector('pending-request,[data-streaming="true"],[data-is-streaming="true"]') ||
    [...document.querySelectorAll('button,[role=button]')].some(b=>
      /^(?:停止回答|停止生成|停止响应|停止回复|Stop generating|Stop response|Stop)$/i.test(b.getAttribute('aria-label')||b.getAttribute('title')||''));
  const result={url, recognized, active: active || (location.hostname==='gemini.google.com' && excludedPartial),
    excludedPartial, partialGeminiReplies, output, receiptHistorySafe, receiptUnsafeThrough, generation,
    pageEpoch:String(performance.timeOrigin)};
  const bytes=new TextEncoder().encode(JSON.stringify(result));
  let compact='';
  for(let i=0;i<bytes.length;i+=8192) compact+=String.fromCharCode(...bytes.subarray(i,i+8192));
  return 'DWD_SHARED_JSON_'+btoa(compact);
}"""


WAIT_EXTRACT = r"""async () => {
  const observed = 'user-query,model-response,.ds-message,[data-message-id],[data-testid="chat-message"]';
  for(let i=0;i<12 && !document.querySelector(observed);i++){
    await new Promise(resolve=>setTimeout(resolve,200));
  }
  return (""" + EXTRACT + r""")();
}"""

BACKFILL_EXTRACT = r"""async () => {
  const observed = 'user-query,model-response,.ds-message,[data-message-id],[data-testid="chat-message"]';
  for(let i=0;i<12 && !document.querySelector(observed);i++){
    await new Promise(resolve=>setTimeout(resolve,200));
  }
  let container=document.querySelector(observed)?.parentElement;
  while(container && container!==document.body && !((container.scrollHeight-container.clientHeight)>8 &&
           /(auto|scroll)/.test(getComputedStyle(container).overflowY))) container=container.parentElement;
  if(container && container!==document.body){
    let idle=0;
    for(let i=0;i<4;i++){
      const before=document.querySelectorAll(observed).length;
      container.scrollTop=0;
      await new Promise(resolve=>setTimeout(resolve,350));
      idle=before===document.querySelectorAll(observed).length?idle+1:0;
      if(idle>=2) break;
    }
  }
  return (""" + EXTRACT + r""")();
}"""


class ConfigurationError(Exception):
    pass


class BrowserNotRunning(Exception):
    pass


DAILY_BROWSER_ABSENT = "已确认日常 Chrome 进程未运行"


class BrowserActionError(RuntimeError):
    pass


class GeminiSendPreflightError(RuntimeError):
    def __init__(self, stage, cause):
        self.stage = stage
        self.cause = cause
        super().__init__(str(cause) + " · " + stage)


UNCONFIRMED_BROWSER_ACTION = "网页操作未确认"
LEGACY_UNCONFIRMED_BROWSER_ACTION = UNCONFIRMED_BROWSER_ACTION + "，继续复用当前浏览器连接"


class AttachmentUploadError(RuntimeError):
    def __init__(self, message, retryable=True):
        super().__init__(message)
        self.retryable = retryable


class AttachmentPreviewPending(AttachmentUploadError):
    def __init__(self, message):
        super().__init__(message, retryable=False)


MEMBER_CONNECTION_REQUIRED = "会员 Chrome 未连接。请在本工作「归集设置」点击「连接 Gemini 浏览器」"
MEMBER_APPROVAL_PENDING = "等待会员 Chrome 的 Playwright 授权。请在授权页选择绑定的 Gemini 标签并确认"

MEMBER_RECONNECT = "DWD_MEMBER_RECONNECT_REQUIRES_ACTION"
DAILY_FALLBACK_READY = "专用 Chrome 已重连两次，核对日常 Chrome 后备"
DAILY_FALLBACK_WAIT = "等待日常 Chrome 后备连接，请在归集设置主动连接"

# The installed Playwright MCP can create a new browser backend within the same
# process after a disconnect. Its Chrome launcher may be called only once for
# this explicit consent attempt. Chrome still owns the approval itself.
MEMBER_LAUNCH_GUARD = r"""
const childProcess = require("node:child_process");
const spawn = childProcess.spawn;
let started = false;
childProcess.spawn = function (file, args, options) {
    const approval = Array.isArray(args) && args.some(arg =>
        typeof arg === "string" &&
        /^chrome-extension:\/\/mmlmfjhmonkocbjadbfplnigmagldckm\/connect\.html(?:\?|$)/.test(arg));
    if (approval) {
        if (started) throw new Error("DWD_MEMBER_RECONNECT_REQUIRES_ACTION");
        started = true;
    }
    return spawn.apply(this, arguments);
};
require("node:module").syncBuiltinESMExports();
"""


class MemberReconnectRequired(RuntimeError):
    pass


def is_default_chrome(profile):
    appdata = os.environ.get("LOCALAPPDATA")
    default = Path(appdata) / "Google" / "Chrome" / "User Data" if appdata else None
    return default is not None and os.path.normcase(os.path.abspath(profile)) == os.path.normcase(str(default))


def check_browser(profile):
    # A Playwright extension connection can start Chrome even in background mode.
    script = r"""
$want = $env:DAILY_WORK_DESK_READER_PROFILE.TrimEnd('\')
$chrome = @(Get-CimInstance Win32_Process -Filter "Name='chrome.exe'" -ErrorAction Stop |
    Where-Object SessionId -eq ([System.Diagnostics.Process]::GetCurrentProcess().SessionId))
$chrome |
  Where-Object { $_.CommandLine -and $_.CommandLine -notmatch '\s--type=' } |
  ForEach-Object {
    $match = [regex]::Match($_.CommandLine, '(?i)(?:^|\s)(?:"--user-data-dir=([^"]+)"|--user-data-dir=(?:"([^"]+)"|([^\s"]+)))')
    if (!$match.Success -and $env:DWD_DEFAULT_CHROME -eq '1') { 'ready'; exit }
    foreach ($slot in 1..3) {
      if ($match.Groups[$slot].Success -and $match.Groups[$slot].Value.TrimEnd('\') -ieq $want) { 'ready'; exit }
    }
  }
if ($chrome | Where-Object { !$_.CommandLine }) { exit 2 }
exit 3
"""
    env = os.environ.copy()
    env["DAILY_WORK_DESK_READER_PROFILE"] = profile
    env["DWD_DEFAULT_CHROME"] = "1" if is_default_chrome(profile) else "0"
    checked = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
        env=env, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=12,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if checked.returncode != 0 or b"ready" not in checked.stdout.split():
        if checked.returncode == 3 and is_default_chrome(profile):
            raise BrowserNotRunning(DAILY_BROWSER_ABSENT)
        raise BrowserNotRunning()


def connector(config, model):
    if model not in ("DeepSeek", "Gemini"):
        raise ConfigurationError("Unknown model")
    try:
        settings = tomllib.loads(Path(config).read_text(encoding="utf-8-sig"))["mcp_servers"]
        cfg = settings["playwright_" + model.lower()]
        if not cfg["command"]:
            raise ValueError("Empty browser connector command")
        return cfg
    except (OSError, KeyError, ValueError, TypeError) as exc:
        raise ConfigurationError("Local browser connector is not configured") from exc


def daily_chrome_connector(config, token=None):
    cfg = connector(config, "Gemini")
    args = list(cfg.get("args") or [])
    # The production wrapper force-selects dedicated CDP even when its caller
    # clears the endpoint. Use the same installed Playwright CLI without it.
    if args and Path(args[0]).name.casefold() == "gemini-playwright-cdp.cjs":
        args = args[1:]
    if not args or Path(args[0]).name.casefold() != "cli.js":
        raise ConfigurationError("日常 Chrome 后备需要本机 Playwright 扩展入口")
    cli = Path(args[0])
    if not cli.is_absolute() or not cli.is_file():
        raise ConfigurationError("日常 Chrome 后备的本机 Playwright 入口不存在")
    env = dict(cfg.get("env") or {})
    for key in ("PLAYWRIGHT_MCP_CDP_ENDPOINT", "PLAYWRIGHT_MCP_USER_DATA_DIR", "PLAYWRIGHT_MCP_CONFIG"):
        env[key] = ""
    args = [str(cli), "--extension"]
    if token:
        args += ["--profile-dir-name", "Default", "--redact-url-params", "token", "--timeout-navigation", "9000"]
        env["PLAYWRIGHT_MCP_EXTENSION_TOKEN"] = token
        env["PLAYWRIGHT_MCP_BACKGROUND"] = "true"
    return dict(cfg, args=args, env=env)


def read_daily_chrome_credential(encrypted):
    import ctypes
    from ctypes import wintypes

    class DataBlob(ctypes.Structure):
        _fields_ = [("size", wintypes.DWORD), ("data", ctypes.c_void_p)]

    backing = ctypes.create_string_buffer(encrypted)
    source = DataBlob(len(encrypted), ctypes.cast(backing, ctypes.c_void_p))
    result = DataBlob()
    free = ctypes.windll.kernel32.LocalFree
    free.argtypes = [ctypes.c_void_p]
    free.restype = ctypes.c_void_p
    if not ctypes.windll.crypt32.CryptUnprotectData(ctypes.byref(source), None, None, None, None, 1, ctypes.byref(result)):
        raise ConfigurationError("无法解密日常 Chrome 连接令牌")
    try:
        value = ctypes.string_at(result.data, result.size).decode("ascii")
        prefix = "PLAYWRIGHT_MCP_EXTENSION_TOKEN="
        if value.startswith(prefix):
            value = value[len(prefix):].strip()
        if not re.fullmatch(r"[A-Za-z0-9_+/=-]{12,256}", value):
            raise ConfigurationError("日常 Chrome 连接令牌格式无效")
        return value
    finally:
        ctypes.memset(result.data, 0, result.size)
        free(result.data)


class Reader:
    def __init__(self, cfg, profile, session_name=None, protect_member_reconnect=False):
        if (session_name and is_default_chrome(profile) and "--extension" in cfg.get("args", [])
                and sys.argv[1:2] != ["--gemini-session"]):
            raise ConfigurationError("日常 Chrome 的工作台连接由常驻进程独占，请通过 persistent_gemini 复用")
        check_browser(profile)
        self.profile = profile
        env = os.environ.copy()
        env.update({str(k): str(v) for k, v in cfg.get("env", {}).items()})
        self.awaiting_extension = is_default_chrome(profile) and not env.get("PLAYWRIGHT_MCP_CDP_ENDPOINT")
        self.extension_attach_id = None
        if not self.awaiting_extension:
            env["PLAYWRIGHT_MCP_BACKGROUND"] = "true"
            env["PLAYWRIGHT_MCP_NO_TAB_GROUP"] = "true"
        if session_name:
            env.pop("PLAYWRIGHT_MCP_NO_TAB_GROUP", None)
            env["PLAYWRIGHT_MCP_SESSION_NAME"] = session_name
            env["PLAYWRIGHT_MCP_SESSION_COLOR"] = "green"
        self.launch_guard = None
        args = cfg.get("args", [])
        if protect_member_reconnect:
            if Path(cfg["command"]).name.lower() not in ("node", "node.exe"):
                raise ConfigurationError("会员 Chrome 的 MCP 配置需要直接启动 Node.js")
            self.launch_guard = tempfile.TemporaryDirectory(prefix="dwd-member-chrome-")
            guard = Path(self.launch_guard.name) / "limit-chrome-consent.cjs"
            guard.write_text(MEMBER_LAUNCH_GUARD, encoding="ascii")
            args = ["--require", str(guard), *args]
        try:
            self.process = subprocess.Popen([cfg["command"], *args],
                cwd=cfg.get("cwd"), env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                stderr=subprocess.DEVNULL, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        except OSError:
            if self.launch_guard is not None:
                self.launch_guard.cleanup()
            raise
        self.inbox = Queue()
        self.ordinal = 0
        Thread(target=self.receive, daemon=True).start()

    def receive(self):
        for line in self.process.stdout:
            try:
                self.inbox.put(json.loads(line))
            except (ValueError, UnicodeError):
                continue
        self.inbox.put(None)

    def send(self, msg):
        self.process.stdin.write(json.dumps({"jsonrpc": "2.0", **msg}, ensure_ascii=True).encode("ascii") + b"\n")
        self.process.stdin.flush()

    def start_call(self, method, params):
        self.ordinal += 1
        self.send({"id": self.ordinal, "method": method, "params": params})
        return self.ordinal

    def receive_call(self, token, seconds):
        limit = time.monotonic() + seconds
        while True:
            try:
                message = self.inbox.get(timeout=max(0, limit - time.monotonic()))
            except Empty:
                return None
            if message is None:
                raise RuntimeError("Browser connector disconnected")
            if message.get("id") == token:
                if "error" in message:
                    raise BrowserActionError("Browser connector returned an error")
                return message["result"]
            if time.monotonic() >= limit:
                return None

    def extension_result(self, seconds):
        if self.extension_attach_id is None:
            return None
        result = self.receive_call(self.extension_attach_id, seconds)
        if result is not None:
            self.extension_attach_id = None
            if result.get("isError"):
                # A rejected or expired attach must never be retried by the background worker.
                raise RuntimeError("Chrome extension connection did not complete")
            self.awaiting_extension = False
        return result

    def call(self, method, params):
        if self.awaiting_extension and method == "tools/call" and params["name"] == "browser_tabs":
            if self.extension_attach_id is None:
                self.extension_attach_id = self.start_call(method, params)
            result = self.extension_result(48)
            if result is None:
                raise BrowserNotRunning(MEMBER_APPROVAL_PENDING)
            return result
        result = self.receive_call(self.start_call(method, params), 12)
        if result is None:
            raise TimeoutError("Read-only browser call timed out")
        return result

    def tool(self, name, arguments):
        result = self.call("tools/call", {"name": name, "arguments": arguments})
        if result.get("isError"):
            errors = " ".join(x.get("text", "") for x in result.get("content", []) if x.get("type") == "text")
            if MEMBER_RECONNECT in errors:
                raise MemberReconnectRequired()
            if re.search(r"extension connection closed|browser connection closed",
                         errors, re.IGNORECASE):
                raise RuntimeError("Browser connector disconnected")
            # MCP error text may include file paths, tab content and the request body.
            chooser = re.search(r"\bfile[\s_-]*chooser\b", errors, re.I)
            raise BrowserActionError(UNCONFIRMED_BROWSER_ACTION + " · " + name +
                                     (" · 文件选择器占用" if chooser else ""))
        return "\n".join(x.get("text", "") for x in result.get("content", []) if x.get("type") == "text")

    def initialize(self):
        if self.ordinal == 0:
            self.call("initialize", {"protocolVersion": "2024-11-05", "capabilities": {},
                                      "clientInfo": {"name": "DailyWorkDesk", "version": "2"}})
            self.send({"method": "notifications/initialized"})

    def extract(self, target):
        self.initialize()
        tabs = self.tool("browser_tabs", {"action": "list"})
        initial = re.search(r"(?m)^- (\d+): \(current\)", tabs)
        existing = re.search(r"(?m)^- (\d+):[^\r\n]*\(" + re.escape(target) + r"/?\)\s*$", tabs)
        if existing is None:
            if re.search(r"(?m)^- \d+: \(current\)[^\r\n]*\(about:blank\)\s*$", tabs):
                # The extension gives this private connection an empty initial tab.
                self.tool("browser_navigate", {"url": target})
            else:
                self.tool("browser_tabs", {"action": "new", "url": target})
        elif initial is None or existing.group(1) != initial.group(1):
            # The extension relay suppresses tab/window activation in background mode.
            self.tool("browser_tabs", {"action": "select", "index": int(existing.group(1))})
        raw = self.tool("browser_evaluate", {"function": WAIT_EXTRACT if existing else BACKFILL_EXTRACT})
        return decode_extraction(raw)

    def close(self):
        try:
            self.process.stdin.close()
        except OSError:
            pass
        try:
            self.process.wait(timeout=2)
        except subprocess.TimeoutExpired:
            self.process.terminate()
            try:
                self.process.wait(timeout=2)
            except subprocess.TimeoutExpired:
                self.process.kill()
                self.process.wait()
        if self.launch_guard is not None:
            self.launch_guard.cleanup()


class TabNotObservable(Exception):
    pass


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def local_debug_json(host, path):
    http = build_opener(ProxyHandler({}), NoRedirect())
    with http.open("http://" + host + path, timeout=3) as response:
        return json.loads(response.read(1024 * 1024))


def profile_debug_endpoint(profile):
    with (Path(profile) / "DevToolsActivePort").open(encoding="ascii") as marker:
        port, identity = marker.read(512).splitlines()
    if not re.fullmatch(r"[0-9]{1,5}", port) or not 1 <= int(port) <= 65535 or not re.fullmatch(
            r"/devtools/browser/[a-fA-F0-9-]{36}", identity):
        raise ValueError("Invalid Chrome debug marker")
    host = "127.0.0.1:" + port
    endpoint = "ws://" + host + identity
    if local_debug_json(host, "/json/version").get("webSocketDebuggerUrl") != endpoint:
        raise ValueError("Chrome debug marker no longer matches the profile")
    return endpoint


class ExistingConversationTab:
    def __init__(self, profile):
        self.profile = profile

    def read(self, target, script, exact=False, cursors=None, page_id=None, close_if=None, recovery_close_if=None, allow_slash=False):
        # The debug marker ties the loopback endpoint to the selected Chrome profile.
        try:
            import websocket
            host = urlsplit(profile_debug_endpoint(self.profile)).netloc
            debug_url = "ws://" + host
            allowed = (target,) if exact and not allow_slash else (target, target + "/")
            tabs = [tab for tab in local_debug_json(host, "/json/list") if tab.get("type") == "page"
                    and tab.get("url") in allowed]
            if page_id is not None:
                tabs = [tab for tab in tabs if tab["id"] == page_id]
            if tabs and cursors is not None:
                # Each view may have a different history window. Keep native question/reply
                # pairs from one view intact; the workbench deduplicates across observations.
                tabs.sort(key=lambda item: item["id"])
                previous = cursors.get(target, "")
                tab = next((item for item in tabs if item["id"] > previous), tabs[0])
                cursors[target] = tab["id"]
                tabs = [tab]
            if len(tabs) != 1:
                if exact:
                    return len(tabs), None
                raise ValueError("Missing or duplicate original tab")
            tab = tabs[0]
            tab_id = tab.get("id", "")
            address = debug_url + "/devtools/page/" + tab_id
            if not re.fullmatch(r"[A-Fa-f0-9]{32}", tab_id) or tab.get("webSocketDebuggerUrl") != address:
                raise ValueError("Unexpected Chrome target identity")
            # This script only reads the DOM. Verify location again inside that same
            # execution context before looking at any text, in case the tab changed.
            location_check = ("location.href" if exact and not allow_slash else
                              "location.origin + location.pathname.replace(/\\/$/, '')")
            expression = ("(() => { if (location.search || location.hash || " + location_check +
                          " !== " + json.dumps(target) + ") return null; return (" + script + ")(); })()")
            socket = websocket.create_connection(address, timeout=4, suppress_origin=True,
                                                 http_no_proxy=["127.0.0.1"])
            try:
                socket.send(json.dumps({"id": 1, "method": "Runtime.evaluate", "params": {
                    "expression": expression, "returnByValue": True, "awaitPromise": True, "silent": True }}))
                reply = json.loads(socket.recv())
                if (close_if is not None or recovery_close_if is not None) and page_id and exact and reply.get("id") == 1:
                    state = reply.get("result", {}).get("result", {}).get("value")
                    if state and ((state == close_if and state["idle"] and not state.get("focused", state["visible"])) or
                                  (state == recovery_close_if and state["safe"])):
                        socket.send(json.dumps({"id": 2, "method": "Page.close"}))
            finally:
                socket.close(timeout=1)  # Disconnect the inspection socket, not the Chrome tab.
            if reply.get("id") != 1:
                raise ValueError("Unexpected Chrome reply")
            raw = reply["result"]["result"].get("value")
            if raw is None and not exact:
                raise ValueError("Original tab has moved or is not readable")
            return 1, raw
        except (ImportError, OSError, ValueError, KeyError, RuntimeError, AttributeError, TypeError):
            raise TabNotObservable() from None
        except websocket.WebSocketException:
            raise TabNotObservable() from None

    def extract(self, target):
        _, raw = self.read(target, EXTRACT)
        return decode_extraction(raw)

    def probe(self, model, target):
        check_target(model, target)
        selector = {
            "Gemini": "user-query,model-response",
            "DeepSeek": '[data-message-id],.ds-message,[data-testid="chat-message"],[data-message-author-role]'
        }[model]
        script = "() => document.readyState !== 'loading' && Boolean(document.querySelector(" + json.dumps(selector) + "))"
        try:
            count, readable = self.read(target, script, exact=True, allow_slash=model == "Gemini")
        except TabNotObservable:
            try:
                profile_debug_endpoint(self.profile)
            except (OSError, ValueError):
                return {"State": "无法连接指定 Chrome 的调试端口", "ExactMatches": None, "BrowserConnected": False}
            return {"State": "原页读取失败", "ExactMatches": None, "BrowserConnected": True}
        if count != 1:
            state = "未打开匹配标签" if count == 0 else "有多个精确匹配标签"
        else:
            state = "原对话可读" if readable is True else "原对话历史尚不可核验"
        return {"State": state, "ExactMatches": count, "BrowserConnected": True}


# UI Automation sees each Chrome window's displayed document. A background tab is
# never selected. Unlike CDP, this path cannot enumerate URLs of background tabs.
WINDOW_SNAPSHOT = r"""
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$scope = [Windows.Automation.TreeScope]::Descendants
$docType = [Windows.Automation.ControlType]::Document
$value = [Windows.Automation.ValuePattern]::Pattern
$walk = [Windows.Automation.TreeWalker]::RawViewWalker
function Condition($property,$expected) {
    New-Object Windows.Automation.PropertyCondition($property,$expected)
}
function DisplayedDocuments {
    foreach ($process in Get-CimInstance Win32_Process -Filter "Name='chrome.exe'") {
        if (!$process.CommandLine -or $process.CommandLine -match '(?:^|\s)--type=') { continue }
        $flag = [regex]::Match($process.CommandLine, '(?i)(?:^|\s)(?:"--user-data-dir=([^"]+)"|--user-data-dir=(?:"([^"]+)"|([^\s"]+)))')
        if (!$flag.Success -and $env:DWD_OBSERVE_DEFAULT -ne '1') { continue }
        $dir = if ($flag.Success) { @($flag.Groups[1..3] | Where-Object Success)[0].Value } else {
            Join-Path $env:LOCALAPPDATA 'Google\Chrome\User Data'
        }
        if ([IO.Path]::GetFullPath($dir).TrimEnd('\') -ine $env:DWD_OBSERVE_PROFILE) { continue }
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll(
            [Windows.Automation.TreeScope]::Children,(Condition ([Windows.Automation.AutomationElement]::ProcessIdProperty) ([int]$process.ProcessId)))
        foreach ($window in $windows) {
            $docs = $window.FindAll($scope,(Condition ([Windows.Automation.AutomationElement]::ControlTypeProperty) $docType))
            foreach ($doc in $docs) {
                if ($walk.GetParent($doc).Current.ClassName -cne 'Chrome_RenderWidgetHostHWND') { continue }
                if ($doc.GetCurrentPattern($value).Current.Value -ceq $env:DWD_OBSERVE_TARGET) { $doc }
            }
        }
    }
}
function AncestorTurn($element) {
    for ($e=$walk.GetParent($element); $e -and $e.Current.ControlType -ne $docType; $e=$walk.GetParent($e)) {
        if ($e.Current.ClassName -cmatch '(?:^| )conversation-container(?: |$)') { return $e }
    }
}
function QueryLines($element) {
    if ($element.Current.ClassName -cmatch '(?:^| )query-text-line(?: |$)') {
        $textPattern.RangeFromChild($element).GetText(-1).TrimEnd([char[]]@(13,10))
        return
    }
    for ($c=$walk.GetFirstChild($element); $c; $c=$walk.GetNextSibling($c)) { QueryLines $c }
}
$documents = @(DisplayedDocuments)
if ($documents.Count -ne 1) { throw 'No unique displayed original' }
$doc = $documents[0]
$textPattern = $doc.GetCurrentPattern([Windows.Automation.TextPattern]::Pattern)
$nodes = $doc.FindAll($scope,[Windows.Automation.Condition]::TrueCondition)
$rows = [Collections.Generic.List[object]]::new()
$seen = @{}
$queries = @($nodes | Where-Object { $_.Current.AutomationId -cmatch '^user-query-content-\d+$' })
$active = @($nodes | Where-Object { $_.Current.ControlType -eq [Windows.Automation.ControlType]::Button -and $_.Current.Name -match '^(停止回答|停止生成|停止响应|停止回复|Stop generating|Stop response|Stop)$' }).Count -gt 0
$partial = $false
foreach ($q in $queries) {
    $turn = AncestorTurn $q
    if (!$turn) { throw 'Missing turn' }
    $id = $turn.Current.AutomationId
    if ($id -cnotmatch '^[a-fA-F0-9]{8,64}$' -or $seen.ContainsKey($id)) { throw 'Ambiguous turn ID' }
    $seen[$id] = $true
    $lines = @(QueryLines $q)
    $prompt = ($lines -join [Environment]::NewLine).Trim()
    if (!$prompt) { throw 'Unreadable prompt' }
    $index = $rows.Count
    $rows.Add(@{ Author='用户'; Text=$prompt; Id=$id })
    $contents = $turn.FindAll($scope,[Windows.Automation.Condition]::TrueCondition)
    $answers = @($contents | Where-Object { $_.Current.AutomationId -cmatch '^model-response-message-contentr_[A-Fa-f0-9]{8,64}$' })
    if ($answers.Count -gt 1) { throw 'Ambiguous answer' }
    $buttons = @($contents | Where-Object { $_.Current.ControlType -eq [Windows.Automation.ControlType]::Button -and $_.Current.Name -match '^(答得好|答得不好|Good response|Bad response)$' })
    if ($answers.Count -eq 0 -or !$buttons.Count -or ($active -and $q -eq $queries[-1])) { $partial=$true; continue }
    $answer = $answers[0]
    $owner = AncestorTurn $answer
    if (!$owner -or ![Windows.Automation.Automation]::Compare($owner,$turn)) { throw 'Unmatched answer' }
    $answerText = $textPattern.RangeFromChild($answer).GetText(-1).Trim()
    if (!$answerText) { throw 'Unreadable answer' }
    $rows.Add(@{ Author='Gemini'; Text=$answerText; Id=$answer.Current.AutomationId.Substring('model-response-message-content'.Length); PromptIndex=$index })
}
if ($doc.GetCurrentPattern($value).Current.Value -cne $env:DWD_OBSERVE_TARGET) { throw 'Document changed' }
@{url=$env:DWD_OBSERVE_TARGET; recognized=($queries.Count -gt 0); active=$active; excludedPartial=$partial; output=$rows.ToArray()} | ConvertTo-Json -Compress -Depth 5
"""


class DisplayedGeminiConversation:
    def __init__(self, profile):
        self.profile = os.path.abspath(profile).rstrip(os.sep)

    def extract(self, target):
        check_target("Gemini", target)
        env = dict(os.environ, DWD_OBSERVE_PROFILE=self.profile, DWD_OBSERVE_TARGET=target,
                   DWD_OBSERVE_DEFAULT="1" if is_default_chrome(self.profile) else "0")
        result = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", WINDOW_SNAPSHOT],
                                env=env, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, timeout=22,
                                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        if result.returncode:
            raise TabNotObservable()
        return json.loads(result.stdout.decode("utf-8-sig"))


WINDOW_TAB_REPAIR = r"""
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,WindowsBase
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class RepairInput {
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X,Y; }
    [DllImport("user32.dll")] public static extern bool ShowWindowAsync(IntPtr h,int mode);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr h);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h,IntPtr process);
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint from,uint to,bool attach);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] public static extern bool ScreenToClient(IntPtr h,ref Point p);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h,uint message,IntPtr wparam,IntPtr lparam);
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h,uint flags);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags,uint dx,uint dy,uint data,UIntPtr extra);
}
'@
$e=[Windows.Automation.AutomationElement]
$scope=[Windows.Automation.TreeScope]
$types=[Windows.Automation.ControlType]
$walker=[Windows.Automation.TreeWalker]::RawViewWalker
$selection=[Windows.Automation.SelectionItemPattern]::Pattern
$invoke=[Windows.Automation.InvokePattern]::Pattern
$value=[Windows.Automation.ValuePattern]::Pattern
$target=$env:DWD_REPAIR_TARGET
$profile=$env:DWD_REPAIR_PROFILE
function Property($property,$expected) {
    [Windows.Automation.PropertyCondition]::new($property,$expected)
}
function BrowserWindows {
    foreach ($p in Get-CimInstance Win32_Process -Filter "Name='chrome.exe'") {
        if ($p.SessionId -ne [Diagnostics.Process]::GetCurrentProcess().SessionId -or !$p.CommandLine -or
            $p.CommandLine -match '(?:^|\s)--type=') { continue }
        $flag=[regex]::Match($p.CommandLine,'(?i)(?:^|\s)(?:"--user-data-dir=([^"]+)"|--user-data-dir=(?:"([^"]+)"|([^\s"]+)))')
        $dir=if($flag.Success){ @($flag.Groups[1..3] | Where-Object Success)[0].Value }
             else { Join-Path $env:LOCALAPPDATA 'Google/Chrome/User Data' }
        if ([IO.Path]::GetFullPath($dir).TrimEnd('\') -ine $profile) { continue }
        $e::RootElement.FindAll($scope::Children,(Property $e::ProcessIdProperty ([int]$p.ProcessId))) |
            Where-Object { $_.Current.ClassName -eq 'Chrome_WidgetWin_1' }
    }
}
function WindowTabs($window) {
    $container=$window.FindFirst($scope::Descendants,(Property $e::ClassNameProperty 'TabContainer'))
    if (!$container) { throw '未能读取 Chrome 标签栏' }
    $group=$null
    for($item=$walker.GetFirstChild($container);$item;$item=$walker.GetNextSibling($item)) {
        if ($item.Current.ClassName -eq 'TabGroupHeader') { $group=$item; continue }
        if ($item.Current.ClassName -ne 'Tab') { continue }
        $name=$item.Current.Name
        if ($name -notmatch ' - (?:属于“.+”群组|Part of group .+)$') { $group=$null }
        [pscustomobject]@{Tab=$item;Group=$group;Name=$name}
    }
}
function CurrentAddress($window) {
    $edits=$window.FindAll($scope::Descendants,(Property $e::AutomationIdProperty 'view_1012'))
    if ($edits.Count -ne 1) { throw '未能唯一核对 Chrome 地址栏' }
    $address=$edits[0]
    if ($address.Current.HasKeyboardFocus) { throw 'Chrome 地址栏正在编辑' }
    $address.GetCurrentPattern($value).Current.Value
}
function IsTarget([string]$address) {
    if (!$address) { return $false }
    if ($address -notmatch '^[a-z]+://') { $address='https://'+$address }
    [uri]$url=$null
    [uri]::TryCreate($address,[UriKind]::Absolute,[ref]$url) -and $url.Scheme -eq 'https' -and
        !$url.UserInfo -and
        $url.GetLeftPart([UriPartial]::Path).TrimEnd('/') -ceq $target
}
function CheckIdle($window) {
    $docs=$window.FindAll($scope::Descendants,(Property $e::ControlTypeProperty $types::Document))
    $page=@($docs | Where-Object {
        $pattern=$null
        $_.TryGetCurrentPattern($value,[ref]$pattern) -and (IsTarget $pattern.Current.Value)
    })
    if ($page.Count -ne 1) { throw '绑定原页暂不能核对草稿及生成状态' }
    $nodes=$page[0].FindAll($scope::Descendants,[Windows.Automation.Condition]::TrueCondition)
    foreach ($node in $nodes) {
        $name=$node.Current.Name
        if ($name -match '^(停止回答|停止生成|停止响应|停止回复|Stop generating|Stop response|Stop|移除文件|Remove file)(?:$|\s|[：:])') {
            throw '绑定原页仍在生成或有待发送附件，稍后核对'
        }
    }
    $editors=@($nodes | Where-Object { $_.Current.ControlType -eq $types::Edit -and
        $_.Current.Name -match '^(为 Gemini 输入提示|Enter a prompt for Gemini)$' })
    if ($editors.Count -ne 1) { throw '绑定原页编辑区暂不能核对' }
    $text=$null
    if ($editors[0].TryGetCurrentPattern($value,[ref]$text)) { $draft=$text.Current.Value }
    elseif ($editors[0].TryGetCurrentPattern([Windows.Automation.TextPattern]::Pattern,[ref]$text)) {
        $draft=$text.DocumentRange.GetText(-1)
    } else { throw '绑定原页草稿暂不能读取' }
    if (("$draft").Trim()) { throw '绑定原页有未发送草稿，稍后核对' }
}
function CloseGroup($window,$group) {
    $hwnd=[IntPtr]$window.Current.NativeWindowHandle
    if ([RepairInput]::IsIconic($hwnd)) { [void][RepairInput]::ShowWindowAsync($hwnd,9) }
    [void][RepairInput]::SetForegroundWindow($hwnd)
    if ([RepairInput]::GetForegroundWindow() -ne $hwnd) {
        $from=[RepairInput]::GetCurrentThreadId()
        $to=[RepairInput]::GetWindowThreadProcessId([RepairInput]::GetForegroundWindow(),[IntPtr]::Zero)
        if ($to -and $from -ne $to -and [RepairInput]::AttachThreadInput($from,$to,$true)) {
            try {
                [void][RepairInput]::BringWindowToTop($hwnd)
                [void][RepairInput]::SetForegroundWindow($hwnd)
            } finally { [void][RepairInput]::AttachThreadInput($from,$to,$false) }
        }
    }
    $rect=$group.Current.BoundingRectangle
    if ($rect.IsEmpty -or $rect.Width -le 0 -or !(IsTarget (CurrentAddress $window))) {
        throw '标签组位置发生变化，保留原页'
    }
    $point=[RepairInput+Point]::new()
    $point.X=[int]($rect.Left+$rect.Width/2);$point.Y=[int]($rect.Top+$rect.Height/2)
    if ([RepairInput]::GetForegroundWindow() -eq $hwnd -and
        [RepairInput]::GetAncestor([RepairInput]::WindowFromPoint($point),2) -eq $hwnd) {
        $before=[RepairInput+Point]::new()
        [void][RepairInput]::GetCursorPos([ref]$before)
        try {
            if (![RepairInput]::SetCursorPos($point.X,$point.Y)) { throw '无法定位标签组菜单' }
            [RepairInput]::mouse_event(8,0,0,0,[UIntPtr]::Zero)
            [RepairInput]::mouse_event(16,0,0,0,[UIntPtr]::Zero)
        } finally { [void][RepairInput]::SetCursorPos($before.X,$before.Y) }
    } else {
        if (![RepairInput]::ScreenToClient($hwnd,[ref]$point) -or $point.X -lt 0 -or $point.Y -lt 0) {
            throw '无法定位目标窗口内的标签组菜单'
        }
        $pointParam=[IntPtr](($point.Y -shl 16) -bor ($point.X -band 0xffff))
        if (![RepairInput]::PostMessage($hwnd,0x0204,[IntPtr]2,$pointParam) -or
            ![RepairInput]::PostMessage($hwnd,0x0205,[IntPtr]0,$pointParam)) {
            throw 'Chrome 未接收目标分组菜单操作'
        }
    }
    $buttons=@()
    for ($i=0;$i -lt 12 -and !$buttons.Count;$i++) {
        $buttons=@($window.FindAll($scope::Descendants,(Property $e::ControlTypeProperty $types::Button)) |
            Where-Object { $_.Current.Name -match '^(关闭标签页组|Close tab group)(?:\s|$)' })
        if (!$buttons.Count) { Start-Sleep -Milliseconds 75 }
    }
    if ($buttons.Count -ne 1 -or !(IsTarget (CurrentAddress $window))) { throw '未能核对关闭标签页组操作' }
    $buttons[0].GetCurrentPattern($invoke).Invoke()
}
$closed=0
$found=0
$inspect=$env:DWD_REPAIR_INSPECT -eq '1'
$observedWindow=$false
for ($pass=0;$pass -lt 12;$pass++) {
    $match=$null
    foreach ($window in @(BrowserWindows)) {
        $container=$window.FindFirst($scope::Descendants,(Property $e::ClassNameProperty 'TabContainer'))
        if (!$container) { continue }
        $observedWindow=$true
        $tabs=@(WindowTabs $window)
        $original=@($tabs | Where-Object { $_.Tab.GetCurrentPattern($selection).Current.IsSelected } | Select-Object -First 1)
        foreach ($entry in $tabs) {
            if ($entry.Name -notmatch $env:DWD_REPAIR_SERVICE) { continue }
            $tab=$entry.Tab
            $select=$tab.GetCurrentPattern($selection)
            if (!$select.Current.IsSelected) { $select.Select() }
            # Let Chrome publish the selected tab's address before classifying it.
            for ($i=0;$i -lt 10 -and !$select.Current.IsSelected;$i++) { Start-Sleep -Milliseconds 65 }
            if (!$select.Current.IsSelected) { throw '未能选择待核对的 Chrome 标签' }
            Start-Sleep -Milliseconds 120
            if (!(IsTarget (CurrentAddress $window))) { continue }
            if ($inspect) { $found++; continue }
            $match=$entry
            break
        }
        if (!$match) {
            if ($original.Count) { $original[0].Tab.GetCurrentPattern($selection).Select() }
            continue
        }
        if (!$match.Tab.GetCurrentPattern($selection).Current.IsSelected -or !(IsTarget (CurrentAddress $window))) {
            throw '原页已切换，停止关闭'
        }
        if ($env:DWD_REPAIR_REQUIRE_IDLE -eq '1') {
            try { CheckIdle $window }
            catch {
                if ($original.Count) { $original[0].Tab.GetCurrentPattern($selection).Select() }
                throw
            }
        }
        $runtime=$match.Tab.GetRuntimeId() -join ','
        $single=$match.Group -and @($tabs | Where-Object {
            $_.Group -and [Windows.Automation.Automation]::Compare($_.Group,$match.Group)
        }).Count -eq 1
        $buttons=@($match.Tab.FindAll($scope::Descendants,(Property $e::ControlTypeProperty $types::Button)) |
            Where-Object { $_.Current.Name -match '^(关闭|Close)(?:\s+tab)?$' })
        if ($buttons.Count -eq 1) {
            $buttons[0].GetCurrentPattern($invoke).Invoke()
        } elseif ($single) { CloseGroup $window $match.Group }
        else { throw '未能唯一找到原标签的关闭按钮' }
        $remaining=$true
        for ($i=0;$i -lt 14 -and $remaining;$i++) {
            Start-Sleep -Milliseconds 100
            try {
                $remaining=@(WindowTabs $window | Where-Object { ($_.Tab.GetRuntimeId() -join ',') -eq $runtime }).Count -ne 0
            } catch [Windows.Automation.ElementNotAvailableException] { $remaining=$false }
        }
        if ($remaining) { throw 'Chrome 尚未确认目标标签已关闭' }
        $closed++
        break
    }
    if (!$match) {
        if (!$observedWindow) { throw '未能读取日常 Chrome 标签栏' }
        @{Closed=$closed;Found=$found}|ConvertTo-Json -Compress; exit 0
    }
}
throw '关闭次数达到上限，停止恢复'
"""


def daily_tab_operation(profile, model, target, timeout, require_idle=False, inspect=False):
    env = dict(os.environ, DWD_REPAIR_PROFILE=os.path.abspath(profile).rstrip(os.sep),
               DWD_REPAIR_TARGET=target, DWD_REPAIR_REQUIRE_IDLE="1" if require_idle else "0",
               DWD_REPAIR_INSPECT="1" if inspect else "0",
               DWD_REPAIR_SERVICE=r"(?:^| - )(?:Google )?Gemini(?:$| - )"
               if model == "Gemini" else r"(?:^| - )DeepSeek(?:$| - )")
    checked = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", WINDOW_TAB_REPAIR],
                             env=env, capture_output=True, timeout=timeout,
                             creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if checked.returncode:
        details = checked.stderr.decode("utf-8-sig", errors="replace")
        reason = next((line.strip() for line in details.splitlines() if re.search(r"[\u4e00-\u9fff]", line)), "")
        raise ModelUnavailable("绑定标签核对未确认" + (" · " + reason[:100] if reason else ""))
    return json.loads(checked.stdout.decode("utf-8-sig"))["Found" if inspect else "Closed"]


def close_bound_tabs(profile, model, target, timeout=45, require_idle=False):
    check_target(model, target)
    if is_default_chrome(profile):
        return daily_tab_operation(profile, model, target, timeout, require_idle)

    endpoint = ensure_dedicated_chrome(profile, background=True)
    host = urlsplit(endpoint).netloc
    matches = lambda: [tab for tab in local_debug_json(host, "/json/list")
                       if tab.get("type") == "page" and tab.get("url") in (target, target + "/")]
    pages = matches()
    client = build_opener(ProxyHandler({}), NoRedirect())
    for page in pages:
        page_id = page.get("id", "")
        if not re.fullmatch(r"[A-Fa-f0-9]{32}", page_id) or profile_debug_endpoint(profile) != endpoint:
            raise ModelUnavailable("专用 Chrome 标签实例已变化，等待核对")
        if not any(current["id"] == page_id for current in matches()):
            raise ModelUnavailable("专用 Chrome 原页发生变化，等待核对")
        with client.open("http://" + host + "/json/close/" + page_id, timeout=3):
            pass
    for _ in range(15):
        if not matches():
            return len(pages)
        time.sleep(.1)
    raise ModelUnavailable("专用 Chrome 尚未确认目标标签已关闭")


class GeminiSidecarReader:
    def __init__(self, profile, cursors=None, allow_window_fallback=True, recover_completed_copy=False):
        self.profile = profile
        self.cursors = cursors
        self.allow_window_fallback = allow_window_fallback
        self.recover_completed_copy = recover_completed_copy

    @staticmethod
    def view_turns(view):
        output = view["output"]
        for i, prompt in enumerate(output):
            if prompt["Author"] != "用户":
                continue
            reply = output[i + 1] if i + 1 < len(output) else None
            if reply is None or reply["Author"] != "Gemini" or reply["PromptIndex"] != i:
                reply = None
            yield prompt, reply

    @staticmethod
    def prompt_key(prompt):
        return (prompt["Id"], prompt["Text"], prompt.get("AttachmentNames"), prompt.get("ImageCount"))

    @staticmethod
    def same_reply(first, second):
        return (first["Id"] == second["Id"] and
                (first.get("Markdown") or first["Text"]) == (second.get("Markdown") or second["Text"]))

    def completed_copy(self, tabs, target, script, count):
        host = urlsplit(profile_debug_endpoint(self.profile)).netloc
        pages = [p for p in local_debug_json(host, "/json/list") if p.get("type") == "page" and p.get("url") in (target, target + "/")]
        if len(pages) != count:
            return None
        views = []
        for page in pages:
            _, raw = tabs.read(target, script, exact=True, page_id=page["id"], allow_slash=True)
            if raw is None:
                return None
            view = decode_extraction(raw)
            turns = list(self.view_turns(view))
            if not view["recognized"] or not turns or view["url"] != target:
                return None
            views.append((view, turns))
        if len({turns[-1][0]["Id"] for _, turns in views}) > 1:
            return self.extended_copy(views)
        # Archived and still-streaming views must identify the same native turn.
        # Do not resolve edits, distinct regenerations or conflicting completed texts.
        tails = []
        completed = []
        for view, turns in views:
            prompt, reply = turns[-1]
            tail_id = reply["Id"] if reply else view["partialGeminiReplies"].get(prompt["Id"])
            tails.append((self.prompt_key(prompt), tail_id))
            if reply:
                completed.append((view, (reply["Text"], reply.get("Markdown"))))
        if not completed or tails[0][1] is None or any(key != tails[0] for key in tails):
            return None
        if any(body != completed[0][1] for _, body in completed):
            return None
        return max((view for view, _ in completed if not view["active"]),
                   key=lambda view: len(view["output"]), default=None)

    def extended_copy(self, views):
        def compatible(left, right, old_view):
            prompt, reply = left
            old_prompt, old_reply = right
            if prompt["Id"] != old_prompt["Id"]:
                return False
            if old_reply is not None:
                return reply is not None and self.same_reply(reply, old_reply)
            partial_id = old_view["partialGeminiReplies"].get(old_prompt["Id"])
            return self.prompt_key(prompt) == self.prompt_key(old_prompt) and (
                not partial_id or (reply is not None and reply["Id"] == partial_id))

        def extends(turns, old_view, earlier):
            newest = turns[-1]
            anchor, previous_reply = earlier[-1]
            if not any(compatible(turn, (anchor, previous_reply), old_view) for turn in turns[:-1]):
                return False
            copies = [i for i, (prompt, _) in enumerate(earlier) if prompt["Id"] == newest[0]["Id"]]
            if not copies:
                return True
            # Virtualized histories can repeat older turns after the newest one. Require the other
            # view to corroborate both the same newest reply and the original order of that pair.
            return all(compatible(newest, earlier[i], old_view) for i in copies) and any(
                compatible((anchor, previous_reply), turn, old_view) for turn in earlier[:copies[0]])

        candidates = []
        for index, (view, turns) in enumerate(views):
            prompt, reply = turns[-1]
            if view["receiptUnsafeThrough"] >= prompt["ReceiptOrdinal"]:
                continue
            if any(self.prompt_key(previous) != self.prompt_key(prompt) or
                   (answer is not None and (reply is None or any(
                       answer.get(key) != reply.get(key) for key in ("Id", "Text", "Markdown"))))
                   for previous, answer in turns[:-1] if previous["Id"] == prompt["Id"]):
                continue
            if all(extends(turns, old_view, other) for i, (old_view, other) in enumerate(views) if i != index):
                candidates.append(view)
        if len(candidates) == 1:
            return dict(candidates[0], observationOnly=True)
        return None

    def extract(self, target):
        check_target("Gemini", target)
        script = "() => (" + EXTRACT + ")(true)"
        tabs = ExistingConversationTab(self.profile)
        try:
            count, raw = tabs.read(target, script, exact=True, cursors=self.cursors, allow_slash=True)
        except TabNotObservable:
            if not self.allow_window_fallback:
                raise TabNotObservable("等待专用 Chrome 本机直连") from None
            return DisplayedGeminiConversation(self.profile).extract(target)
        if count == 0:
            raise TabNotObservable("未打开绑定的 Gemini 原页")
        if count > 1:
            if self.recover_completed_copy:
                completed = self.completed_copy(tabs, target, script, count)
                if completed is not None:
                    completed["receiptHistorySafe"] = False
                    return completed
            raise TabNotObservable("同一专用 Chrome 内有多个绑定原页，等待核对重复标签")
        if raw is None:
            raise TabNotObservable("等待绑定原页载入")
        return decode_extraction(raw)


MODEL_CHECK = """
    const shown=node=>node.getClientRects().length && !node.closest('[aria-hidden=true]');
    const modelButton=()=>document.querySelector('[data-test-id=bard-mode-menu-button]');
    const openMenu=()=>[...document.querySelectorAll('[role=menuitemradio],[role=option]')].filter(shown);
    const textLines=node=>(node.innerText||'').split('\\n').map(i=>i.trim()).filter(Boolean);
    const available=node=>!node.disabled && node.getAttribute('aria-disabled')!=='true' &&
        !/(?:^|[-_])upsell(?:[-_]|$)/i.test(node.getAttribute('data-test-id')||'');
    const checked=node=>node.getAttribute('aria-checked')==='true'||node.getAttribute('aria-selected')==='true';
    const delay=()=>new Promise(resolve=>setTimeout(resolve,120));
    const modelLabels={
        '4 Neon':['深入分析','更深入的分析','Neon','4 Neon'],
        '4 Hydrogen':['日常帮助','Hydrogen','4 Hydrogen'],
        '4 Carbon':['代码和复杂工作','Carbon','4 Carbon'],
        '自动':['自动','Auto']
    };
    const thinkLabels={'中':['中','中等','Medium'],'低':['低','Low'],'高':['高','High']};
    function matchesButton(control,labels) {
        if(!control || !labels) return false;
        const name=control.getAttribute('aria-label')||'';
        return textLines(control).some(t=>labels.includes(t)) ||
            labels.some(label=>name.endsWith('“'+label+'”') || name.endsWith('"'+label+'"'));
    }
    const thinkButton=()=>[...document.querySelectorAll('button,[role=button]')].filter(node=>
        shown(node) && node!==modelButton() && (/thinking.*(?:level|budget)|reasoning.*(?:level|effort)/i.test(
        node.getAttribute('data-test-id')||'') || /思考(?:强度|等级|级别)|推理强度|thinking level|reasoning effort/i.test(
        (node.getAttribute('aria-label')||'')+' '+(node.title||''))));
    function combinedModeLabels() {
        const button=modelButton();
        if(!button) return [];
        const name=button.getAttribute('aria-label')||'';
        const quoted=name.match(/[“"]([^”"]+)[”"]$/);
        return [textLines(button).join(' '),quoted?.[1]||''].map(v=>v.replace(/\\s+/g,' ').trim());
    }
    function hasModel(model) {
        const labels=modelLabels[model]||[];
        const levels=Object.values(thinkLabels).flat();
        return matchesButton(modelButton(),labels) || combinedModeLabels().some(raw=>
            labels.some(label=>levels.some(level=>raw===label+' '+level)));
    }
    function matchesGeminiSettings(settings) {
        if(!hasModel(settings.Model)) return false;
        if(!settings.Thinking) return true;
        const labels=thinkLabels[settings.Thinking]||[];
        const names=modelLabels[settings.Model]||[];
        if(combinedModeLabels().some(raw=>names.some(model=>labels.some(level=>raw===model+' '+level)))) return true;
        const thinking=thinkButton();
        return thinking.length===1 && matchesButton(thinking[0],labels);
    }
"""

MODEL_APPLY = MODEL_CHECK + """
    async function choose(button, choice, selectedDisplay, nested=false) {
        if(!button || !shown(button) || !available(button) || button.getAttribute('aria-expanded')==='true') return false;
        button.click();
        try {
            if(nested){
                const selector='[role=menuitem][aria-haspopup]';
                const recognized=['思考等级','思考强度','推理强度','Thinking level','Reasoning effort'];
                let submenu=[];
                for(let attempt=0;attempt<8 && !submenu.length;attempt++){
                    await delay();
                    submenu=[...document.querySelectorAll(selector)].filter(n=>shown(n) &&
                        (recognized.includes(textLines(n)[0]) || recognized.includes(n.getAttribute('aria-label'))));
                }
                if(submenu.length!==1 || !available(submenu[0])) return false;
                if(submenu[0].getAttribute('aria-expanded')!=='true')submenu[0].click();
            }
            let options=[];
            for(let attempt=0;attempt<8 && !options.length;attempt++){
                await delay();
                options=openMenu().filter(choice);
            }
            if(options.length!==1 || !available(options[0])) return false;
            if(!checked(options[0])) options[0].click();
        } finally {
            if(button.isConnected && button.getAttribute('aria-expanded')==='true')button.click();
        }
        for(let attempt=0;attempt<10;attempt++){
            if(selectedDisplay())return true;
            await delay();
        }
        return false;
    }
    async function applyGemini(settings) {
        const modelIsSelected=()=>hasModel(settings.Model);
        if(!modelIsSelected() && !await choose(modelButton(), option=>{
            const values=textLines(option);
            return settings.Model==='自动'
                ? ['自动','Auto'].includes(values[0])
                : values.includes(settings.Model);
        },modelIsSelected)) return 'DWD_MODEL_UNAVAILABLE';
        if(settings.Thinking){
            const selected=()=>matchesGeminiSettings(settings);
            if(!selected()){
                const buttons=thinkButton(), labels=thinkLabels[settings.Thinking];
                if(!labels || buttons.length>1) return 'DWD_THINKING_UNAVAILABLE';
                const nested=buttons.length===0;
                if(!await choose(nested?modelButton():buttons[0],option=>{
                    const value=(textLines(option)[0]||option.getAttribute('aria-label')||'').replace(/^已选中\s+/,'');
                    return labels.some(label=>value===label || value.startsWith(label+' '));
                },selected,nested))
                    return 'DWD_THINKING_UNAVAILABLE';
            }
        }
        return 'DWD_MODEL_READY';
    }

"""


class ModelUnavailable(RuntimeError):
    pass


def stage_gemini_upload(root, files):
    # Chrome's file chooser returns before the page reads or compresses the
    # File object. Keep the backing files through delayed preview polling.
    root = root.resolve(strict=True)
    now = time.time()
    for directory in root.glob("dwd-pending-upload-*"):
        try:
            if (re.fullmatch(r"dwd-pending-upload-[0-9a-f]{32}", directory.name)
                    and not directory.is_symlink() and directory.resolve().parent == root
                    and now - directory.stat().st_mtime > 30 * 60):
                shutil.rmtree(directory)
        except OSError:
            continue  # Chrome can still hold an older preview file open.
    directory = root / ("dwd-pending-upload-" + uuid4().hex)
    directory.mkdir()
    copies = []
    for index, file in enumerate(files):
        slot = directory / str(index)
        slot.mkdir()
        copies.append(str(shutil.copyfile(file, slot / Path(file).name)))
    return copies


GEMINI_UPLOAD_MENU_ITEMS = r"""
    function uploadMenuItems(){
        const visible=n=>n.getClientRects().length && getComputedStyle(n).visibility==='visible';
        const label=t=>/^(?:上传文件|upload files?)(?:[.。].*)?$/i.test((t||'').trim());
        const controls='button,[role=menuitem],[role=button]';
        const found=new Set();
        for(const menu of document.querySelectorAll('gem-menu,[role=menu]')){
            if(!visible(menu)) continue;
            for(const item of menu.querySelectorAll(controls)){
                if(!visible(item)||item.disabled||item.getAttribute('aria-disabled')==='true') continue;
                const labels=[item.getAttribute('aria-label'),item.innerText,...[...item.querySelectorAll('span')]
                    .filter(n=>n.closest(controls)===item && visible(n)).map(n=>n.innerText)];
                if(labels.some(label)) found.add(item);
            }
        }
        return [...found].filter(n=>![...found].some(child=>child!==n && n.contains(child)));
    }
"""


GEMINI_PREVIEW_ORDER = r"""
            function previewOrder(){
                if(chips.length!==expected.length || chips.some(n=>n.querySelector('.loading,[aria-busy="true"]'))) return null;
                const draft=window.__dailyWorkDeskOwnedDraft;
                const selected=draft?.key===key && draft.editor===editor && draft.selectedFiles;
                const picked=Array.isArray(selected) && selected.length===expected.length &&
                    selected.slice().sort().every((n,i)=>n===expected.slice().sort()[i]);
                const available=chips.slice(), order=[];
                const known=draft?.dailyVerifiedChips || [];
                for(const name of expected){
                    const matches=available.filter(chip=>{
                        const label=chipName(chip), previous=known[order.length];
                        if(previous?.src) return previous.src===previewImage(chip);
                        if(known.some(x=>x!==previous && (x.chip===chip || (x.src && x.src===previewImage(chip))))) return false;
                        if(label===name) return true;
                        if(picked && imageNames.includes(name) && (imageNames.length===1 || draft.dailySequential && order.length===known.length) &&
                            /^(?:|image(?: preview)?|图片(?:预览)?|预览图片)$/i.test(label.trim()) && previewImage(chip))
                            return true;
                        if(!picked || !/\.docx$/i.test(name)) return false;
                        const stem=name.slice(0,-5), shown=(chip.innerText || '').trim().split(/\r?\n/)[0];
                        if(shown===stem) return true;
                        const halves=shown.split(/\.\.\.|…/);
                        return halves.length===2 && halves.join('').replace(/\.docx$/i,'').length>=4 && halves.every(part=>!part || part.length>=2) &&
                            [stem,name].some(full=>full.startsWith(halves[0]) && full.endsWith(halves[1]));
                    });
                    if(matches.length!==1) return null;
                    order.push(matches[0]);
                    available.splice(available.indexOf(matches[0]),1);
                }
                return order;
            }
"""


def receipt_file_names_match(expected, shown, selection_verified):
    if sorted(expected) == sorted(shown):
        return True
    if not selection_verified or len(expected) != len(shown):
        return False
    matched = set()
    for label in shown:
        candidates = [i for i, name in enumerate(expected) if name == label]
        if not candidates:
            parts = re.split(r"…|\.\.\.", label)
            if len(parts) != 2 or len(re.sub(r"\.docx$", "", "".join(parts), flags=re.I)) < 4 or any(0 < len(part) < 2 for part in parts):
                return False
            candidates = [i for i, name in enumerate(expected) if name.lower().endswith(".docx") and
                          any(value.startswith(parts[0]) and value.endswith(parts[1]) for value in (name, name[:-5]))]
        if len(candidates) != 1 or candidates[0] in matched:
            return False
        matched.add(candidates[0])
    return True


def daily_external_tabs(rows):
    """Chrome's extension lists its group only. Check the daily window before opening another page."""
    managed = sum(bool(re.search(r"\(https://gemini\.google\.com/[^\s)]*\)[ \t\r]*$", line))
                  for line in rows.splitlines() if re.match(r"^- \d+:", line))
    script = r"""
$ErrorActionPreference='Stop'
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$e=[Windows.Automation.AutomationElement]
$scope=[Windows.Automation.TreeScope]
$root=$e::RootElement
$hasWindow=$false
$count=0
foreach($p in Get-CimInstance Win32_Process -Filter "Name='chrome.exe'"){
    if(!$p.CommandLine -or $p.CommandLine -match '(?:^|\s)--type=') {continue}
    $dir=[regex]::Match($p.CommandLine,'(?i)--user-data-dir=(?:"([^"]+)"|(\S+))')
    if($dir.Success -and (($dir.Groups[1].Value+$dir.Groups[2].Value).TrimEnd('\') -ine "$env:LOCALAPPDATA\Google\Chrome\User Data")) {continue}
    $windows=$root.FindAll($scope::Children,[Windows.Automation.PropertyCondition]::new($e::ProcessIdProperty,[int]$p.ProcessId))
    foreach($window in $windows){
        $tabs=$window.FindAll($scope::Descendants,[Windows.Automation.PropertyCondition]::new($e::ClassNameProperty,'Tab'))
        if(!$tabs.Count){continue}
        $hasWindow=$true
        foreach($tab in $tabs){
            $title=$tab.Current.Name -replace ' - 属于.+$','' -replace ' - Part of group .+$',''
            if($title -match '(?:^| - )(?:Google )?Gemini(?:$| - )'){ $count++ }
        }
    }
}
if(!$hasWindow){exit 1};$count
"""
    try:
        r = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
                           capture_output=True, timeout=8, creationflags=subprocess.CREATE_NO_WINDOW)
        count = int(r.stdout.strip()) if not r.returncode else None
    except (ValueError, OSError, subprocess.TimeoutExpired):
        count = None
    return count is None or count != managed


class BoundGeminiCommand:
    """Only select a tab the operator assigned to this persistent MCP connection."""
    def __init__(self, reader):
        self.reader = reader
        self.reconciled_external = False

    def select(self, target, open_missing=False, restore_missing=False, confirmed_closed=False,
               repair_external=False):
        check_target("Gemini", target)
        self.selection_detail = None
        self.reader.initialize()
        rows = self.reader.tool("browser_tabs", {"action": "list"})
        self.rows = rows
        matches = [index for index, url in re.findall(r"(?m)^- (\d+):[^\r\n]*\((https://[^\s]+)\)[ \t\r]*$", rows)
                   if same_gemini_conversation(url, target)]
        self.match_count = len(matches)
        if not matches and open_missing:
            now = time.monotonic()
            if not hasattr(self.reader, "daily_open_attempts"):
                self.reader.daily_open_attempts = {}
            if now - self.reader.daily_open_attempts.get(target, float("-inf")) < 20:
                self.selection_detail = "上次打开回执待核对，继续核对绑定原页"
                return False
            # Missing in this connection never establishes absence in other Chrome groups.
            if not hasattr(self.reader, "daily_inventory_hold"):
                self.reader.daily_inventory_hold = {}
            cooldown = self.reader.daily_inventory_hold.get(target, 0)
            if target in self.reader.opened_bound_conversations and not restore_missing:
                return False
            if not confirmed_closed and (now < cooldown or daily_external_tabs(rows)):
                self.selection_detail = "绑定原页可能在其他 Chrome 分组，等待按绑定地址核对"
                if now < cooldown or not repair_external:
                    return False
                self.reader.daily_inventory_hold[target] = now + 20
                try:
                    close_bound_tabs(self.reader.profile, "Gemini", target, timeout=12, require_idle=True)
                except (ModelUnavailable, OSError, subprocess.TimeoutExpired) as exc:
                    self.selection_detail = str(exc) if isinstance(exc, ModelUnavailable) else "日常 Chrome 原标签核对未确认"
                    return False
                self.reconciled_external = True
                return self.select(target, open_missing=True, restore_missing=restore_missing,
                                   confirmed_closed=True)
            self.reader.opened_bound_conversations.add(target)
            self.reader.daily_open_attempts[target] = now
            blanks = re.findall(r"(?m)^- (\d+):[^\r\n]*\(about:blank\)[ \t\r]*$", rows)
            if len(blanks) == 1:
                self.reader.tool("browser_tabs", {"action": "select", "index": int(blanks[0])})
                options = ",{waitUntil:'commit',timeout:8000}" if confirmed_closed else ""
                self.reader.tool("browser_run_code_unsafe", {"code": "async p=>{if(p.url()!=='about:blank')throw Error('Tab changed');await p.goto("+json.dumps(target)+options+");}"})
            else:
                self.reader.tool("browser_tabs", {"action": "new", "url": target})
            return self.select(target)
        if len(matches) != 1:
            return False
        if not re.search(r"(?m)^- " + matches[0] + r": \(current\)", rows):
            self.reader.tool("browser_tabs", {"action": "select", "index": int(matches[0])})
        return True

    def select_explicit(self, target, repair_external=False):
        managed = getattr(self.reader, "opened_bound_conversations", None) is not None
        selected = self.select(target, open_missing=managed, restore_missing=managed,
                               repair_external=repair_external)
        if selected and repair_external and managed and not self.reconciled_external and daily_external_tabs(self.rows):
            try:
                if daily_tab_operation(self.reader.profile, "Gemini", target, 10, inspect=True) > 1:
                    close_bound_tabs(self.reader.profile, "Gemini", target, timeout=12, require_idle=True)
                    self.reader.opened_bound_conversations.discard(target)
                    getattr(self.reader, "daily_open_attempts", {}).pop(target, None)
                    return self.select(target, open_missing=True, confirmed_closed=True)
            except (ModelUnavailable, OSError, subprocess.TimeoutExpired):
                # A scan may have found a page with live content. Keep a working
                # managed view usable; a close may also have timed out after taking effect.
                return self.select(target)
        if selected or not managed or self.match_count < 2:
            return selected
        # An explicit connection can encounter a restored duplicate of the
        # same conversation. Reuse it only after checking both pages.
        code = ("async page=>{const target=" + json.dumps(target) + ";" + r"""
                const matches=page.context().pages().filter(p=>{
                    const url=new URL(p.url());
                    return !url.hash && !url.username && !url.password &&
                        url.origin+url.pathname.replace(/\/$/,'')===target;
                });
                if(matches.length<2) return 'DWD_TABS_CHANGED';
                const read=async p=>p.evaluate(async()=>{const state=await (""" + RESTORED_VIEW + r""")();
                    const owned=window.__dailyWorkDeskOwnedDraft;
                    if(!state?.idle || (owned && !owned.clicked && !owned.released)) return null;
                    return JSON.stringify(state.history);
                });
                const keep=matches.includes(page)?page:matches[0];
                const history=await read(keep);
                if(!history) return 'DWD_TABS_CHANGED';
                for(const other of matches.filter(p=>p!==keep)){
                    if(await read(other)!==history || await read(keep)!==history)
                        return 'DWD_TABS_CHANGED';
                    await other.close();
                }
                return 'DWD_DEDUPED';
            }""")
        result = self.reader.tool("browser_run_code_unsafe", {"code": code}).split("### Ran", 1)[0]
        return '"DWD_DEDUPED"' in result and self.select(target)

    def selection_status(self):
        if getattr(self, "selection_detail", None):
            return self.selection_detail
        return "日常 Chrome 连接内的绑定原对话有 " + str(self.match_count) + " 个，等待唯一标签"

    def evaluate(self, target, body):
        check_target("Gemini", target)
        guard = gemini_location_guard("location.href", target)
        return self.reader.tool("browser_evaluate", {"function": "()=>{" + guard + body + "}"})

    def extract(self, target):
        return decode_extraction(self.evaluate(target, "return (" + EXTRACT + ")(true);"))

    def apply_model(self, target, settings):
        if not settings:
            return
        source = MODEL_APPLY + "return applyGemini(" + json.dumps(settings, ensure_ascii=False) + ");"
        status = self.evaluate(target, source).split("### Ran", 1)[0]
        if '"DWD_MODEL_READY"' not in status:
            detail = "思考强度 " + settings["Thinking"] if '"DWD_THINKING_UNAVAILABLE"' in status else settings["Model"]
            raise ModelUnavailable("Gemini 原对话当前无法选中 " + detail + "，消息保留待投递")

    def draft_state(self, target, replace_text=False, resume_text=None):
        settings = "const replaceText=" + json.dumps(replace_text) + ", resumeText=" + json.dumps(resume_text) + ";"
        result = self.evaluate(target, GEMINI_FORM + GEMINI_DRAFT_MATCH + settings + """
            const acceptsText=editor && (replaceText || !editor.innerText.trim() ||
                (resumeText!==null && draftMatches(editor,resumeText)));
            return !acceptsText || chips.length || streaming ? 'DWD_BUSY' : 'DWD_EMPTY';""")
        return '"DWD_EMPTY"' in result.split('### Ran', 1)[0]

    def has_pending_upload(self, target, key):
        result = self.evaluate(target, GEMINI_FORM + GEMINI_DRAFT_MATCH + GEMINI_PREVIEW_REMOVE + GEMINI_OWNED_DRAFT +
                               "return canResumeUpload(" + json.dumps(key) + ") ? 'DWD_RESUME' : 'DWD_NEW';")
        return '"DWD_RESUME"' in result.split("### Ran", 1)[0]

    def has_prepared_draft(self, target, key, text):
        args = json.dumps([key, text.replace("\r\n", "\n").strip()])
        result = self.evaluate(target, GEMINI_FORM + GEMINI_DRAFT_MATCH + GEMINI_OWNED_DRAFT +
                               "return canResumePrepared(..." + args + ") ? 'DWD_PREPARED' : 'DWD_NEW';")
        return '"DWD_PREPARED"' in result.split("### Ran", 1)[0]

    def release_owned_draft(self, target, key=None, keep_owner=False):
        result = self.evaluate(target, GEMINI_FORM + GEMINI_DRAFT_MATCH + GEMINI_PREVIEW_REMOVE + GEMINI_OWNED_DRAFT +
            "const key=" + json.dumps(key) + ", keepOwner=" + json.dumps(keep_owner) + ";" + """
            return (!key || owned?.key===key) && releaseOwned(keepOwner) ? 'DWD_RELEASED' : 'DWD_NOT_OWNED';""")
        return '"DWD_RELEASED"' in result.split('### Ran', 1)[0]

    def discard_unsent_attachments(self, target, key):
        result = self.evaluate(target, GEMINI_DRAFT_MATCH + GEMINI_PREVIEW_REMOVE +
            "const key=" + json.dumps(key) + ";return (async()=>{const read=()=>{" + GEMINI_FORM + GEMINI_OWNED_DRAFT + """
                return {editor, streaming, chips, chipName, ownedChips:attributableChips().length,
                    scope:editor?.closest('input-area-v2,input-area,chat-input') || form};
            };
            let current=read();
            const editor=current.editor, scope=current.scope, text=editor?.innerText;
            const unchanged=next=>next.editor===editor && next.scope===scope && !next.streaming &&
                next.editor?.innerText===text;
            const fileList=(state, files)=>JSON.stringify(files.map(state.chipName).sort());
            const deadline=performance.now()+4000;
            if(!editor || !scope || !unchanged(current)) return 'DWD_WAIT';
            const previous=window.__dailyWorkDeskOwnedDraft;
            if(previous?.key===key && (previous.editor!==editor || previous.clicked || current.chips.length!==current.ownedChips ||
                previous.selectedFiles?.length===0 ||
                (previous.text===null ? text!==previous.initialText : !draftMatches(editor,previous.text))))
                return 'DWD_WAIT';
            while(current.chips.length){
                if(performance.now()>=deadline) return 'DWD_WAIT';
                if(previous?.key===key && (window.__dailyWorkDeskOwnedDraft!==previous ||
                    current.chips.length!==current.ownedChips || previous.selectedFiles?.length===0)) return 'DWD_WAIT';
                const controls=previewRemoveControls(current.chips, scope);
                if(!controls) return 'DWD_WAIT';
                const before=fileList(current,current.chips), after=fileList(current,current.chips.slice(1));
                controls[0].click();
                while(true){
                    await new Promise(resolve=>setTimeout(resolve,75));
                    current=read();
                    if(!unchanged(current) || performance.now()>=deadline) return 'DWD_WAIT';
                    const actual=fileList(current,current.chips);
                    if(actual===after) break;
                    if(actual!==before) return 'DWD_WAIT';
                }
            }
            return 'DWD_EMPTY';
        })();""")
        return '"DWD_EMPTY"' in result.split('### Ran', 1)[0]

    def record_not_clicked(self, request, action, *args):
        result = subprocess.run([request["executable"], action, *args], capture_output=True, timeout=8, check=True,
                                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        decision = json.loads(result.stdout.decode("utf-8-sig"))
        if not (decision.get("Released") or decision.get("Recorded")):
            raise RuntimeError("Unused Gemini claim was not released")

    def begin_preparation(self, request, kind, key):
        result = subprocess.run([request["executable"], "--gemini-prepare-send",
                                 request["workId"], request["target"], kind, key],
                                capture_output=True, timeout=8, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        if result.returncode or not json.loads(result.stdout.decode("utf-8-sig")).get("Allowed"):
            return False
        self.progress_request = [request["executable"], "--gemini-send-progress", request["workId"], request["target"], kind, key]
        self.report_progress("prepare")
        return True

    def report_progress(self, step, attachment=0, attachments=0):
        request = getattr(self, "progress_request", None)
        if request is None:
            return
        try:
            subprocess.run(request + [step, str(attachment), str(attachments)], capture_output=True, timeout=3,
                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        except (OSError, subprocess.TimeoutExpired):
            pass  # Status reporting must not interrupt a send already in progress.

    def deliver(self, request, snapshot):
        pending = request["pending"]
        target = request["target"]
        files = pending.get("Files") or []
        key = "reply:" + pending["BatchId"]
        if not self.begin_preparation(request, "reply", pending["BatchId"]):
            return "等待已开始准备的 Gemini 消息投递完成"
        if not ((files and self.has_pending_upload(target, key)) or self.has_prepared_draft(target, key, pending["Text"])):
            self.release_owned_draft(target)
            if not self.draft_state(target, replace_text=True):
                check = subprocess.run([request["executable"], "--gemini-sidecar-session", request["workId"],
                                        target, "reply", pending["BatchId"]], capture_output=True, timeout=8,
                                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
                current = json.loads(check.stdout.decode("utf-8-sig")).get("pending") if not check.returncode else None
                if not current or current.get("Text") != pending["Text"]:
                    return "本轮投递领取或优先级已变化，重新核对队列"
                if not self.discard_unsent_attachments(target, key):
                    return "等待原页草稿或附件可以安全替换"
        prompts = [row["Id"] for row in snapshot["Messages"] if row["Author"] == "用户"]
        if not prompts:
            return "等待核对原页最近一条提问"

        registered = pending.get("RegisteredUpload")
        attempt = uuid4().hex if registered or request.get("selection") else None

        def claim_prepared(flags):
            args = [request["executable"], "--gemini-sidecar-claim", request["workId"], pending["BatchId"], prompts[-1]]
            if attempt:
                args.extend((flags if "1" in flags else "-", attempt))
            elif "1" in flags:
                args.append(flags)
            claim = subprocess.run(args, capture_output=True, timeout=8,
                                   creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            return not claim.returncode and json.loads(claim.stdout.decode("utf-8-sig")).get("Text") == pending["Text"]

        def record_not_clicked():
            action = "--gemini-sidecar-upload-not-clicked" if registered else "--gemini-sidecar-not-clicked"
            self.record_not_clicked(request, action, request["workId"], pending["BatchId"], attempt)
            return "未点击发送，等待 Dot 核对补发" if registered else "未点击发送，等待重新核对网页"

        self.apply_model(target, request.get("selection"))
        return self.send_checked(target, key, pending["Text"],
                                 files, request["executable"], claim_prepared, replace_text=True,
                                 not_clicked=record_not_clicked if attempt else None,
                                 settings=request.get("selection"))

    def direct(self, request, reply):
        ticket = request["direct"]
        target = request["target"]
        prompts = [row for row in reply["Messages"] if row["Author"] == "用户"]
        ids = [row["Id"] for row in prompts]
        anchor = ticket["Anchor"]
        files = ticket["Attachments"]
        names = sorted(f["Name"] for f in files)
        # Gemini displays paragraph boundaries with extra blank lines in the native turn.
        def displayed_lines(text):
            return [line for line in text.strip().splitlines() if line]
        def attachments_match(row):
            shown = sorted(row.get("AttachmentNames") or [])
            image_count = row.get("ImageCount", 0)
            flags = ticket.get("PreviewImageFlags") or ""
            verified = len(flags) == len(files) and all(flag in "01" for flag in flags)
            if not image_count:
                return receipt_file_names_match(names, shown, verified)
            return (verified and flags.count("1") == image_count and receipt_file_names_match(
                    [f["Name"] for f, flag in zip(files, flags) if flag == "0"], shown, True))
        if anchor is not None or ticket.get("QuestionId"):
            question = ticket.get("QuestionId")
            suffix = []
            expected = []
            if question is None and anchor in ids:
                assigned = set(ticket.get("OtherReceiptIds") or [])
                expected = [displayed_lines(ticket["Text"])]
                if ticket.get("ReceiptAlternateText"):
                    expected.append(displayed_lines(ticket["ReceiptAlternateText"]))
                suffix = prompts[ids.index(anchor)+1:]
                matches = [r["Id"] for r in suffix
                           if r["Id"] not in assigned and displayed_lines(r["Text"]) in expected
                           and attachments_match(r)]
                if len(matches) == 1:
                    question = matches[0]
            if question and question in ids:
                reply["DirectQuestion"] = question
                answers = [r for r in reply["Messages"] if r["Author"] == "Gemini" and r.get("QuestionId") == question]
                if len(answers) == 1:
                    reply["DirectAnswer"] = answers[0].get("Markdown") or answers[0]["Text"]
                    reply["DirectAnswerId"] = answers[0]["Id"]
                return "已核对本轮原页消息"
            missing = self.missing_direct_context(ticket, reply, anchor, suffix, expected)
            if missing:
                reply["DirectReceiptAbsent"] = True
            if self.confirm_missing_direct(request, reply, missing):
                reply["DirectMissingAttempt"] = ticket["Attempt"]
            return "等待核对本轮原页消息"
        if expired_direct_receipt_only(request):
            return "请求已过期，仅核对原页回执"
        replace_text = ticket.get("ReplaceDraftText") is True
        if reply["State"] != "已同步" or not ids:
            return "等待原页空闲"
        key = "direct:" + ticket["Id"]
        if not self.begin_preparation(request, "direct", ticket["Id"]):
            return "当前请求尚未取得准备顺序，等待 Gemini 队列"
        resume_upload = bool((files and self.has_pending_upload(target, key)) or self.has_prepared_draft(target, key, ticket["Text"]))
        if not replace_text and not resume_upload:
            self.release_owned_draft(target)
            if not self.draft_state(target):
                return "等待原页空闲"
        self.apply_model(target, request.get("selection"))
        with tempfile.TemporaryDirectory(prefix="dwd-gemini-") as staging:
            paths = []
            for index, f in enumerate(files):
                name = f["Name"]
                if not name or Path(name).name != name or name in (".", "..") or ":" in name:
                    raise ValueError("Invalid attachment name")
                directory = Path(staging) / str(index)
                directory.mkdir()
                paths.append(str(shutil.copyfile(f["Path"], directory / name)))
            attempt = uuid4().hex

            def claim_prepared(flags):
                args = [request["executable"], "--gemini-direct-claim", ticket["Id"], ids[-1],
                        flags if "1" in flags else "-", attempt]
                claim_page = "daily-backup" if request.get("dailyFallbackAnchor") or request.get("preferDaily") else reply.get("PageEpoch")
                if claim_page:
                    args.append(claim_page)
                claim = subprocess.run(args, capture_output=True, timeout=8,
                                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
                if claim.returncode:
                    return False
                decision = json.loads(claim.stdout.decode("utf-8-sig"))
                return "expired" if decision.get("Expired") else decision.get("Allowed")
            def record_not_clicked():
                self.record_not_clicked(request, "--gemini-direct-not-clicked", ticket["Id"], attempt)
                return "未点击发送，等待重新核对网页"

            for upload_attempt in range(2):
                if replace_text:
                    check = subprocess.run([request["executable"], "--gemini-direct-replace-draft", ticket["Id"]],
                                           capture_output=True, timeout=8,
                                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
                    if check.returncode or not json.loads(check.stdout.decode("utf-8-sig")).get("Allowed"):
                        return "本轮已过期、已领取或有更新的用户消息，重新核对队列"
                    if not upload_attempt and not resume_upload and not self.discard_unsent_attachments(target, key):
                        return "等待原页草稿或附件可以安全替换"
                try:
                    return self.send_checked(target, key, ticket["Text"], paths,
                                             request["executable"], claim_prepared, replace_text,
                                             not_clicked=record_not_clicked,
                                             settings=request.get("selection"), retrying=bool(upload_attempt))
                except AttachmentUploadError as exc:
                    # This error is emitted before a send claim or a click. Recheck the live page and
                    # the queue, including replacement permission, before another attempt can upload.
                    if upload_attempt or not exc.retryable or not replace_text:
                        raise
                    time.sleep(.5)
                    current = snapshot(self, "Gemini", target)
                    if current["State"] != "已同步" or [r for r in current["Messages"] if r["Author"] == "用户"] != prompts:
                        return "附件上传失败，未点击发送；原页有变化，等待重新核对"

    @staticmethod
    def missing_direct_context(ticket, reply, anchor, suffix, expected):
        attempt = ticket.get("Attempt")
        page = reply.get("PageEpoch")
        messages = reply["Messages"]
        anchor_row = next((row for row in messages if row["Author"] == "用户" and row["Id"] == anchor), {})
        anchor_order = anchor_row.get("ReceiptOrdinal")
        unsafe_order = reply.get("ReceiptUnsafeThrough")
        # Never retry when any copy of the same text is visible, including ambiguous attachment matches.
        latest = suffix[-1]["Id"] if suffix else anchor
        if (not attempt or not expected or
                reply["State"] != "已同步" or not reply.get("ReceiptHistorySafe") or
                not isinstance(anchor_order, int) or not isinstance(unsafe_order, int) or unsafe_order >= anchor_order or
                not page or not messages or messages[-1].get("QuestionId") != latest or
                any([line for line in row["Text"].strip().splitlines() if line] in expected for row in suffix)):
            return None
        visible_prompts = tuple((row["Id"], row["Text"], tuple(row.get("AttachmentNames") or ()), row.get("ImageCount", 0))
                                for row in [anchor_row, *suffix])
        return (attempt, page, visible_prompts, messages[-1]["Id"])

    def confirm_missing_direct(self, request, reply, stamp):
        ticket = request["direct"]
        if not hasattr(self.reader, "direct_receipt_checks"):
            self.reader.direct_receipt_checks = {}
        checks = self.reader.direct_receipt_checks
        key = (request["target"], ticket["Id"])
        moved = ticket.get("ClaimedPage") and reply.get("PageEpoch") != ticket["ClaimedPage"]
        # Only a reloaded page or a later, completed turn can clear an earlier click claim.
        if not ticket.get("CanCheckMissingReceipt") or not stamp or not (moved or len(stamp[2]) > 1):
            checks.pop(key, None)
            return False
        previous = checks.get(key)
        if previous is None or previous[0] != stamp:
            checks[key] = (stamp, time.monotonic())
            return False
        if time.monotonic() - previous[1] < 2:
            return False
        checks.pop(key, None)
        return True

    def upload_attachments(self, target, files, executable, replace_text=False, key=None):
        if is_default_chrome(self.reader.profile) and not getattr(self.reader, "debug_endpoint", None):
            self.upload_daily_files(target, files, replace_text, key, executable)
            return
        types = [(Path(file).suffix.lower(), mimetypes.guess_type(file)[0] or "") for file in files]
        media = types if all(mime.startswith("image/") for _, mime in types) else []
        picker = GEMINI_FORM + "const replaceText=" + json.dumps(replace_text) + ", media=" + json.dumps(media) + ";" + """
            if (!editor || (!replaceText && editor.innerText.trim()) || chips.length || streaming) throw Error('Draft busy');
            const inputs=[...document.querySelectorAll('input[type=file]')].filter(n=>!n.disabled && !n.webkitdirectory);
            const imageInputs=media.length ? inputs.filter(n=>{
                const accepts=n.accept.toLowerCase().split(',').map(v=>v.trim());
                return media.every(([extension,mime])=>accepts.includes('image/*') ||
                    accepts.includes(extension) || accepts.includes(mime));
            }) : [];
            const eligible=imageInputs.length ? imageInputs :
                !media.length || inputs.length===1 && !inputs[0].accept.trim() ? inputs : [];
            if(eligible.length===1){eligible[0].click();return 'DWD_CHOOSER';}
            return 'DWD_MENU';"""
        ready = self.evaluate(target, picker)
        if '"DWD_CHOOSER"' not in ready.split('### Ran',1)[0]:
            self.click_upload_item(target, 'button', r'上传和工具|Upload and tools|Add files(?: and tools)?', open_menu=True)
            ready = self.evaluate(target, picker) if media else ""
            if '"DWD_CHOOSER"' not in ready.split('### Ran',1)[0]:
                self.click_upload_item(target, 'menuitem', r'上传文件(?:[.。].*)?|Upload files?(?:[.。].*)?')
        root_file = Path(executable).parent / "data" / "shared-conversations" / "gemini-upload-root.path"
        if not root_file.is_file():
            self.upload_selected_files(files)
            return
        root = Path(root_file.read_text(encoding="utf-8-sig").strip())
        if not root.is_absolute() or not root.is_dir():
            raise ConfigurationError("Invalid Gemini upload root")
        self.upload_selected_files(stage_gemini_upload(root, files))

    def upload_daily_files(self, target, files, replace_text, key=None, executable=None):
        # A Chrome extension cannot grant local path access to its debugger.
        # Supply only this round's registered file bytes to the verified page input.
        paths = [Path(file) for file in files]
        if sum(path.stat().st_size for path in paths) > 50 * 1024 * 1024:
            raise AttachmentUploadError("日常 Chrome 单批附件超过 50 MB", retryable=False)
        payload = [[path.name, mimetypes.guess_type(path)[0] or "application/octet-stream",
                    base64.b64encode(path.read_bytes()).decode("ascii")] for path in paths]
        if key:
            prefix = self.verified_daily_attachment_prefix(target, key, paths)
            while 0 <= prefix < len(paths):
                self.select_one_daily_file(target, key, prefix, paths[prefix], payload[prefix], len(paths), executable)
                self.report_progress("preview", prefix + 1, len(paths))
                for _ in range(16):
                    verified = self.verified_daily_attachment_prefix(target, key, paths)
                    if verified == prefix + 1:
                        break
                    time.sleep(.15)
                else:
                    raise AttachmentPreviewPending("等待本轮附件的逐项预览核对")
                prefix = verified
            if prefix < 0:
                raise AttachmentPreviewPending("等待本轮已选附件及预览核对")
            return
        select_files = GEMINI_FORM + "const replaceText=" + json.dumps(replace_text) + (
            ", files=" + json.dumps(payload) + ";" + """
            const own = window.__dailyWorkDeskOwnedDraft;
            if (!own || own.editor !== editor || own.clicked || own.text !== null || streaming || chips.length ||
                editor.innerText !== own.initialText || (!replaceText && editor.innerText.trim()))
                return 'DWD_DRAFT_CHANGED';
            const candidates = [...document.querySelectorAll('input[type=file]')].filter(input => {
                // Gemini keeps its native chooser input visually hidden; visibility is not
                // evidence that it is the wrong control. Composer ownership and exact
                // post-assignment file verification below provide the safety checks.
                if (input.disabled || input.webkitdirectory ||
                    (files.length > 1 && !input.multiple)) return false;
                if (input.closest('images-files-uploader') && files.some(([,type]) => !type.startsWith('image/')))
                    return false;
                const accepts = input.accept.toLowerCase().split(',').map(value => value.trim());
                return files.every(([name,type]) => accepts.includes('.' + name.split('.').pop().toLowerCase()) ||
                    accepts.includes(type) || accepts.includes(type.split('/')[0] + '/*'));
            });
            const inComposer = candidates.filter(input => form.contains(input));
            const eligible = inComposer.length ? inComposer : candidates;
            if (!eligible.length) return 'DWD_FILE_INPUT_MISSING';
            if (eligible.length !== 1) return 'DWD_FILE_INPUT_UNVERIFIED';
            const selection = new DataTransfer();
            for (const [name,type,b64] of files)
                selection.items.add(new File([Uint8Array.from(atob(b64), char => char.charCodeAt(0))], name, {type}));
            const input = eligible[0];
            input.focus();
            input.files = selection.files;
            const actual = [...input.files].map(file => [file.name, file.size]);
            const wanted = [...selection.files].map(file => [file.name, file.size]);
            const exact = actual.length === wanted.length && wanted.every(([name,size]) =>
                actual.filter(file => file[0] === name && file[1] === size).length ===
                    wanted.filter(file => file[0] === name && file[1] === size).length);
            if (!exact) return 'DWD_FILE_INPUT_UNVERIFIED';
            input.dispatchEvent(new Event('input', {bubbles:true, composed:true}));
            input.dispatchEvent(new Event('change', {bubbles:true, composed:true}));
            return 'DWD_FILES_SELECTED';""")
        status = self.evaluate(target, select_files).split("### Ran", 1)[0]
        if '"DWD_FILE_INPUT_MISSING"' in status:
            self.click_upload_item(target, "button", r"上传和工具|Upload and tools|Add files(?: and tools)?", open_menu=True)
            # The menu creates/replaces the native input asynchronously. Poll only this
            # verified page; do not click the menu again or disturb the user's draft.
            for _ in range(20):
                time.sleep(.1)
                status = self.evaluate(target, select_files).split("### Ran", 1)[0]
                if '"DWD_FILE_INPUT_MISSING"' not in status:
                    break
        if '"DWD_FILES_SELECTED"' not in status:
            raise AttachmentUploadError("日常 Chrome 未核实唯一文件输入框或草稿已变化", retryable=False)

    def select_one_daily_file(self, target, key, index, path, payload, total, executable):
        nonce = uuid4().hex
        args = json.dumps({"key": key, "index": index, "nonce": nonce})
        ownership = GEMINI_FORM + """
            const own=window.__dailyWorkDeskOwnedDraft;
            const valid=own && own.key===arg.key && own.editor===editor && editor.isConnected &&
                !own.clicked && !own.released && own.text===null && editor.innerText===own.initialText &&
                !streaming && (own.selectedFiles?.length||0)===arg.index;
        """
        stage = "附件 " + str(index + 1) + " · "
        if getattr(self, "daily_upload_after_recovery", False) and path.suffix.lower() != ".docx":
            guarded = self.evaluate(target, "const arg=" + args + ";" + ownership + """
                if(!valid) return 'DWD_DRAFT_CHANGED';
                own.dailyChooserAttempt=arg.nonce;
                own.dailyChooserInput=null;
                return 'DWD_READY';""")
            if '"DWD_READY"' not in guarded.split("### Ran", 1)[0]:
                raise AttachmentUploadError(stage + "重连后未核对到本轮附件草稿", retryable=False)
            self.report_progress("drop", index + 1, total)
            self.drop_one_daily_file(target, key, index, nonce, payload, stage + "重连后交接附件", use_input=False)
            return
        self.report_progress("menu-open", index + 1, total)
        try:
            self.click_upload_item(target, 'button', r'上传和工具|Upload and tools|Add files(?: and tools)?', open_menu=True)
        except BrowserActionError as exc:
            raise AttachmentUploadError(stage + "打开上传菜单失败 · " + str(exc), retryable=False) from exc
        self.report_progress("menu-item", index + 1, total)
        menu_state = self.evaluate(target, GEMINI_UPLOAD_MENU_ITEMS + """
            return (async()=>{
                for(let i=0;i<8;i++){
                    if(uploadMenuItems().length===1) return 'DWD_MENU_READY';
                    await new Promise(done=>setTimeout(done,150));
                }
                return 'DWD_NO_ITEM';
            })();""")
        if '"DWD_MENU_READY"' not in menu_state.split("### Ran", 1)[0]:
            raise AttachmentUploadError(stage + "定位「上传文件」失败，菜单内无唯一匹配项", retryable=False)
        self.report_progress("picker", index + 1, total)
        use_pointer = path.suffix.lower() == ".docx"
        code = ("async page=>{" + gemini_location_guard("page.url()",target) + "const arg=" + args +
                ", usePointer=" + json.dumps(use_pointer) + ";" +
                "const node=await page.evaluateHandle(async arg=>{" + ownership + GEMINI_UPLOAD_MENU_ITEMS + """
                    if(!valid) return 'DWD_DRAFT_CHANGED';
                    let items=uploadMenuItems();
                    for(let i=0;!items.length && i<8;i++){
                        await new Promise(done=>setTimeout(done,150));
                        items=uploadMenuItems();
                    }
                    if(window.__dailyWorkDeskOwnedDraft!==own) return 'DWD_DRAFT_CHANGED';
                    if(items.length!==1) return 'DWD_NO_ITEM';
                    own.dailyChooserAttempt=arg.nonce;
                    own.dailyChooserInput=null;
                    return items[0];
                },arg);
                const item=node.asElement();
                if(!item) return await node.jsonValue();
                const capture=page.waitForEvent('filechooser',{timeout:4000}).then(async chooser=>{
                    const el=chooser.element();
                    if(chooser.page()!==page) return false;
                    return page.evaluate(({input,arg})=>{""" + ownership + """
                        if(!valid || own.dailyChooserAttempt!==arg.nonce || input.ownerDocument!==document ||
                            !(input instanceof HTMLInputElement) || input.type!=='file' ||
                            input.disabled || input.webkitdirectory) return false;
                        own.dailyChooserInput=input;
                        input.addEventListener('change',()=>{
                            if(own.dailyChooserInput===input)
                                own.recordDailySelection(input);
                        },{once:true});
                        return true;
                    },{input:el,arg});
                }).catch(()=>false);
                let clicked;
                try {
                    clicked=await page.evaluate(({item,arg,usePointer})=>{""" + ownership + GEMINI_UPLOAD_MENU_ITEMS + """
                        if(!valid || own.dailyChooserAttempt!==arg.nonce) return 'DWD_DRAFT_CHANGED';
                        const items=uploadMenuItems();
                        if(items.length!==1 || items[0]!==item || !item.isConnected) return 'DWD_NO_ITEM';
                        if(usePointer){
                            const r=item.getBoundingClientRect();
                            const x=r.left+r.width/2,y=r.top+r.height/2;
                            const hit=document.elementFromPoint(x,y);
                            return hit && item.contains(hit) ? {x,y} : 'DWD_CLICK_FAILED';
                        }
                        item.click();
                        return 'DWD_CLICKED';
                    },{item,arg,usePointer});
                    if(typeof clicked==='object' && clicked!==null){
                        await page.mouse.click(clicked.x,clicked.y);
                        clicked='DWD_CLICKED';
                    }
                } catch(error) {
                    return error.name==='TimeoutError' ? 'DWD_CLICK_TIMEOUT' : 'DWD_CLICK_FAILED';
                }
                if(clicked!=='DWD_CLICKED') return clicked;
                return await capture ? 'DWD_CAPTURED' : 'DWD_NO_INPUT';
            }""")
        try:
            result = self.reader.tool("browser_run_code_unsafe", {"code": code})
        except BrowserActionError as exc:
            raise AttachmentUploadError(stage + "执行上传控件操作失败 · " + str(exc), retryable=False) from exc
        front = result.split("### Ran", 1)[0]
        # The MCP reports a file chooser as a modal while the Playwright callback
        # above retains its actual element. Omitting paths releases the MCP modal only.
        modal_section = re.search(r"(?ms)^### Modal state[^\n]*\n(.*?)(?=^### |\Z)", result)
        modal = bool(modal_section and "file chooser" in modal_section.group(1).lower())
        outcomes = {
            "DWD_NO_ITEM": "定位「上传文件」失败，菜单内无唯一匹配项",
            "DWD_CLICK_TIMEOUT": "点击「上传文件」超时",
            "DWD_CLICK_FAILED": "点击「上传文件」失败",
            "DWD_NO_INPUT": "点击「上传文件」后未取得文件选择事件",
            "DWD_DRAFT_CHANGED": "定位「上传文件」前草稿已变化",
        }
        detail = next((label for status, label in outcomes.items() if '"' + status + '"' in front), None)
        if detail:
            if not modal and '"DWD_NO_INPUT"' in front:
                self.report_progress("drop", index + 1, total)
                self.drop_one_daily_file(target, key, index, nonce, payload, stage + detail)
                return
            raise AttachmentUploadError(stage + detail, retryable=False)
        if not modal and '"DWD_CAPTURED"' not in front:
            raise AttachmentUploadError(stage + "上传操作没有返回可识别状态", retryable=False)
        self.report_progress("file", index + 1, total)
        if modal:
            # The extension's file chooser can remain modal when asked to read a
            # local path. Dismiss its bookkeeping, then use the verified input
            # captured above with the exact bytes of the authorized attachment.
            self.reader.tool("browser_file_upload", {})
        select = ("const arg=" + args + ", file=" + json.dumps(payload) + ";" + """
            return (async()=>{
                for(let i=0;i<20;i++){
                    const current=window.__dailyWorkDeskOwnedDraft;
                    if(!current || current.dailyChooserAttempt!==arg.nonce) return 'DWD_CHANGED';
                    if(current.dailyChooserInput) break;
                    await new Promise(done=>setTimeout(done,60));
                }
            """ + ownership + """
                const input=own?.dailyChooserInput;
                if(!valid || own.dailyChooserAttempt!==arg.nonce || !input || input.ownerDocument!==document ||
                    input.disabled || input.webkitdirectory) return 'DWD_CHANGED';
                const [name,type,b64]=file, data=new DataTransfer();
                const bytes=Uint8Array.from(atob(b64),c=>c.charCodeAt(0));
                data.items.add(new File([bytes],name,{type}));
                input.files=data.files;
                if(input.files.length!==1 || input.files[0].name!==name || input.files[0].size!==bytes.length)
                    return 'DWD_CHANGED';
                input.dispatchEvent(new Event('input',{bubbles:true,composed:true}));
                const detached=!input.isConnected;
                input.dispatchEvent(new Event('change',{bubbles:true,composed:true}));
                if(detached) own.recordDailySelection(input);
                return own.selectedFiles?.length===arg.index+1 && own.selectedFiles[arg.index]===name ?
                    'DWD_SELECTED' : 'DWD_WAIT_SELECTION';
            })();""")
        selection = self.evaluate(target, select).split("### Ran", 1)[0]
        if '"DWD_SELECTED"' not in selection:
            detail = "文件选择后控件或草稿已变化" if '"DWD_CHANGED"' in selection else "文件已交给选择控件，等待核对选取记录"
            raise AttachmentUploadError(stage + detail, retryable=False)

    def drop_one_daily_file(self, target, key, index, nonce, payload, picker_failure, use_input=True):
        args = json.dumps({"key": key, "index": index, "nonce": nonce, "file": payload, "useInput": use_input})
        code = GEMINI_FORM + GEMINI_UPLOAD_MENU_ITEMS + "const args=" + args + ";" + """
            const own=window.__dailyWorkDeskOwnedDraft;
            const index=args.index;
            const selected=own?.selectedFiles;
            if(!own || own.key!==args.key || own.dailyChooserAttempt!==args.nonce ||
                own.editor!==editor || !editor.isConnected || own.released ||
                own.clicked || own.text!==null || streaming || editor.innerText!==own.initialText ||
                own.dailyChooserInput || own.dailyDropPending || selected?.length===0 ||
                (selected?.length||0)!==index || chips.length!==index ||
                (own.dailyVerifiedChips?.length||0)!==index ||
                (own.dailyVerifiedChips||[]).some(({chip,src})=>!chips.includes(chip)||previewImage(chip)!==src))
                return 'DWD_DRAFT_CHANGED';
            if([...document.querySelectorAll('[role=dialog],[aria-modal=true]')].some(node=>node.getClientRects().length))
                return 'DWD_MENU_BUSY';
            const openMenu=uploadMenuItems();
            if(openMenu.length>1) return 'DWD_MENU_BUSY';
            if(openMenu.length===1){
                const toggles=[...document.querySelectorAll('button,[role=button]')].filter(node=>
                    node.getClientRects().length && !node.disabled && node.getAttribute('aria-disabled')!=='true' &&
                    [node.getAttribute('aria-label'),node.title,node.innerText].some(label=>
                        /^(上传和工具|Upload and tools|Add files(?: and tools)?)$/i.test((label||'').trim())));
                if(toggles.length!==1) return 'DWD_MENU_BUSY';
                toggles[0].click();
            }
            if(window.__dailyWorkDeskOwnedDraft!==own || !editor.isConnected ||
                editor.innerText!==own.initialText || chips.some(chip=>!chip.isConnected))
                return 'DWD_DRAFT_CHANGED';
            const [name,type,encoded]=args.file;
            const bytes=Uint8Array.from(atob(encoded),char=>char.charCodeAt(0));
            if(!own.expectedFiles.some(([expected,size])=>expected===name && size===bytes.length))
                return 'DWD_FILE_CHANGED';
            const transfer=new DataTransfer();
            transfer.items.add(new File([bytes],name,{type}));
            const extension='.'+name.split('.').pop().toLowerCase();
            const inputs=[...document.querySelectorAll('input[type=file]')].filter(input=>{
                if(input.disabled || input.webkitdirectory || input.files?.length) return false;
                if(!type.startsWith('image/') && input.closest('images-files-uploader')) return false;
                const accepts=input.accept.toLowerCase().split(',').map(value=>value.trim());
                return accepts.includes(extension)||accepts.includes(type)||accepts.includes(type.split('/')[0]+'/*');
            });
            const withinComposer=inputs.filter(input=>form.contains(input));
            const eligible=withinComposer.length ? withinComposer : inputs;
            if(args.useInput && eligible.length===1){
                const input=eligible[0];
                own.dailyChooserInput=input;
                input.files=transfer.files;
                input.dispatchEvent(new Event('input',{bubbles:true,composed:true}));
                input.dispatchEvent(new Event('change',{bubbles:true,composed:true}));
                return own.selectedFiles?.length===index+1 ? 'DWD_INPUT_FILLED' : 'DWD_FILE_CHANGED';
            }
            const zones=[...document.querySelectorAll('.xap-uploader-dropzone')].filter(node=>
                node.getClientRects().length && !node.closest('user-query,model-response,[aria-hidden=true]'));
            if(zones.length!==1) return 'DWD_NO_DROPZONE';
            const dropZone=zones[0];
            const dragEvent=name=>new DragEvent(name,{bubbles:true,cancelable:true,composed:true,dataTransfer:transfer});
            own.dailyDropPending=true;
            dropZone.dispatchEvent(dragEvent('dragenter'));
            const acceptsDrop=!dropZone.dispatchEvent(dragEvent('dragover'));
            if(!acceptsDrop){
                dropZone.dispatchEvent(dragEvent('dragleave'));
                own.dailyDropPending=false;
                return 'DWD_DROP_DECLINED';
            }
            dropZone.dispatchEvent(dragEvent('drop'));
            if(own.selectedFiles!==selected) return 'DWD_DRAFT_CHANGED';
            own.dailySequential=true;
            own.selectedFiles=(selected||[]).concat(name);
            own.dailyDropPending=false;
            return 'DWD_DROPPED';"""
        status = self.evaluate(target, code).split("### Ran", 1)[0]
        if '"DWD_DROPPED"' not in status and '"DWD_INPUT_FILLED"' not in status:
            if '"DWD_NO_DROPZONE"' in status:
                detail = "没有定位到唯一的网页附件拖放区"
            elif '"DWD_DROP_DECLINED"' in status:
                detail = "网页附件拖放区未接收这份文件"
            else:
                detail = "网页拖放前的草稿或附件核对未通过"
            raise AttachmentUploadError(picker_failure + " · " + detail, retryable=False)

    def upload_selected_files(self, files):
        try:
            result = self.reader.call("tools/call", {"name": "browser_file_upload", "arguments": {"paths": files}})
        except TimeoutError as exc:
            raise AttachmentUploadError("浏览器上传回执超时", retryable=False) from exc
        if not result.get("isError"):
            return
        error = " ".join(item.get("text", "") for item in result.get("content", []) if item.get("type") == "text")
        if MEMBER_RECONNECT in error:
            raise MemberReconnectRequired()
        if re.search(r"extension connection closed|browser connection closed", error, re.IGNORECASE):
            raise RuntimeError("Browser connector disconnected")
        if re.search(r"No file chooser visible|File chooser is not opened", error, re.IGNORECASE):
            raise AttachmentUploadError("浏览器未接到文件选择框")
        if re.search(r"File access denied|outside allowed roots|ENOENT|EACCES|EPERM", error, re.IGNORECASE):
            raise AttachmentUploadError("浏览器无法读取暂存附件", retryable=False)
        raise AttachmentUploadError("浏览器未确认文件上传", retryable=False)

    def click_upload_item(self, target, role, label, open_menu=False):
        selector = 'button,[role="button"]' if role == 'button' else '[role="menuitem"]'
        self.evaluate(target, GEMINI_UPLOAD_MENU_ITEMS + "const selector=" + json.dumps(selector) +
                      ", pattern=new RegExp(" + json.dumps("^(?:" + label + ")$") +
                      ",'i'), openMenu=" + json.dumps(open_menu) + ";" + """
            const matches=[...document.querySelectorAll(selector)].filter(node=>{
                const names=[node.getAttribute('aria-label'), node.title, node.innerText];
                return node.getClientRects().length && getComputedStyle(node).visibility==='visible' &&
                    names.some(name=>name && pattern.test(name.trim()));
            });
            if(matches.length!==1) throw Error('Upload control not unique');
            const item=matches[0];
            if(item.disabled || item.getAttribute('aria-disabled')==='true') throw Error('Upload control disabled');
            if(openMenu && uploadMenuItems().length===1) return;
            if(!openMenu || item.getAttribute('aria-expanded')!=='true') item.click();
        """)

    def send_checked(self, target, key, text, files, executable, claim_prepared, replace_text=False, resume_text=None,
                     not_clicked=None, settings=None, retrying=False):
        file_order = [(Path(f).name, Path(f).stat().st_size) for f in files]
        expected_files = sorted(file_order)
        prepared = self.evaluate(target, GEMINI_FORM + GEMINI_DRAFT_MATCH + "const key=" + json.dumps(key) +
            ", replaceText=" + json.dumps(replace_text) + ", expectedFiles=" + json.dumps(expected_files) +
            ", fileOrder=" + json.dumps(file_order) + ", resumeText=" + json.dumps(resume_text) +
            ", sendText=" + json.dumps(text.replace("\r\n", "\n").strip()) + ", retrying=" + json.dumps(retrying) + ";" +
            GEMINI_OWNED_DRAFT + """
            const previous=window.__dailyWorkDeskOwnedDraft;
            if(canResumePrepared(key,sendText) && JSON.stringify(previous.expectedFiles)===JSON.stringify(expectedFiles))
                return 'DWD_PREPARED';
            if(canResumeUpload(key) && JSON.stringify(previous.expectedFiles)===JSON.stringify(expectedFiles))
                return 'DWD_RESUME';
            if(retrying && (!previous || previous.key!==key || editor!==previous.editor || !editor ||
                streaming || chips.length || previous.clicked || previous.text!==null ||
                previous.selectedFiles?.length===0 || editor.innerText!==previous.initialText))
                return 'DWD_RETRY_DRAFT_CHANGED';
            if (!editor || streaming || chips.length || (!replaceText && editor.innerText.trim() &&
                (resumeText===null || !draftMatches(editor,resumeText))))
                throw Error('Draft busy');
            previous?.selectionObserver?.abort();
            const draft={key, editor, initialText:editor.innerText, text:null, chips:[], clicked:false,
                expectedFiles, replaceText, selectedFiles:null, selectionObserver:new AbortController()};
            window.__dailyWorkDeskOwnedDraft=draft;
            draft.recordDailySelection=input=>{
                if(!input || input.type!=='file' || !input.files?.length || draft.released) return false;
                const files=[...input.files].map(f=>[f.name,f.size]), names=files.map(f=>f[0]);
                const already=draft.selectedFiles;
                if(draft.lastSelectionInput===input && draft.lastSelectionAttempt===draft.dailyChooserAttempt &&
                    draft.lastSelectionIndex===already?.length && files.length===1 &&
                    files[0][0]===already.at(-1) && files[0][1]===fileOrder[already.length-1][1]) return true;
                if(Array.isArray(already) && !already.length) return false;
                if(draft.dailyChooserInput===input && files.length===1){
                    const index=already?.length || 0, next=fileOrder[index];
                    if(next && (draft.dailyVerifiedChips?.length || 0)===index &&
                        next[0]===files[0][0] && next[1]===files[0][1]){
                        draft.dailySequential=true;
                        draft.selectedFiles=(already || []).concat(names);
                        draft.lastSelectionInput=input;draft.lastSelectionAttempt=draft.dailyChooserAttempt;
                        draft.lastSelectionIndex=draft.selectedFiles.length;
                        return true;
                    }
                } else if(already===null && files.length===expectedFiles.length &&
                    expectedFiles.every(([name,size])=>files.filter(f=>f[0]===name && f[1]===size).length===
                        expectedFiles.filter(f=>f[0]===name && f[1]===size).length)){
                    draft.selectedFiles=names;
                    return true;
                }
                draft.selectedFiles=[];
                return false;
            };
            if(expectedFiles.length) document.addEventListener('change',event=>draft.recordDailySelection(event.target),
                {capture:true,signal:draft.selectionObserver.signal});""")
        if '"DWD_RETRY_DRAFT_CHANGED"' in prepared.split('### Ran', 1)[0]:
            return "附件上传失败，未点击发送；等待原页草稿核对"
        try:
            preparation = prepared.split('### Ran', 1)[0]
            return self.send_owned(target, key, text, files, executable, claim_prepared, replace_text, not_clicked, settings,
                                   resume_upload='"DWD_RESUME"' in preparation,
                                   resume_prepared='"DWD_PREPARED"' in preparation)
        except AttachmentPreviewPending as exc:
            return "工作台已选中文件，等待本轮附件预览 · " + str(exc)
        except (RuntimeError, OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError):
            try:
                self.release_owned_draft(target, key, keep_owner=key.startswith("direct:"))
            except RuntimeError:
                pass  # Never change an unrecognized or no longer reachable draft.
            raise

    def verified_daily_attachment_prefix(self, target, key, files):
        paths = [Path(path) for path in files]
        order = [[path.name, path.stat().st_size] for path in paths]
        image_names = [path.name for path in paths if (mimetypes.guess_type(path.name)[0] or "").startswith("image/")]
        code = (GEMINI_FORM + GEMINI_OWNED_DRAFT + "const key=" + json.dumps(key) +
                ", fileOrder=" + json.dumps(order) + ", expectedFiles=" + json.dumps(sorted(order)) + ", imageNames=" + json.dumps(image_names) + ";" + """
            if(!owned || owned.key!==key || owned.editor!==editor || !editor || streaming || owned.clicked ||
                owned.text!==null || owned.initialText!==editor.innerText ||
                JSON.stringify(owned.expectedFiles)!==JSON.stringify(expectedFiles)) return 'DWD_PREFIX_WAIT';
            const selected=owned.selectedFiles;
            if(selected===null) return chips.length ? 'DWD_PREFIX_WAIT' : 'DWD_PREFIX_0_END';
            if(!selected?.length || selected.length>fileOrder.length) return 'DWD_PREFIX_WAIT';
            const expected=fileOrder.slice(0,selected.length).map(x=>x[0]);
            if(owned.dailySequential ? !selected.every((n,i)=>expected[i]===n) :
                selected.length!==fileOrder.length || JSON.stringify(selected.slice().sort())!==JSON.stringify(expected.slice().sort()))
                return 'DWD_PREFIX_WAIT';
        """ + GEMINI_PREVIEW_ORDER + """
            const order=previewOrder();
            if(!order) return 'DWD_PREFIX_WAIT';
            owned.dailyVerifiedChips=order.map(chip=>({chip,src:previewImage(chip)}));
            return 'DWD_PREFIX_'+order.length+'_END';""")
        output = self.evaluate(target, code).split("### Ran", 1)[0]
        found = re.search(r'"DWD_PREFIX_(\d+)_END"', output)
        return int(found.group(1)) if found else -1

    def send_owned(self, target, key, text, files, executable, claim_prepared, replace_text, not_clicked=None, settings=None,
                   resume_upload=False, resume_prepared=False):
        daily = is_default_chrome(self.reader.profile) and not getattr(self.reader, "debug_endpoint", None)
        if files and not resume_prepared and (not resume_upload or daily and self.verified_daily_attachment_prefix(target, key, files) < len(files)):
            self.upload_attachments(target, files, executable, replace_text, key)
        # Verify the exact files visible in the composer before filling or sending.
        images = [Path(f).name for f in files if (mimetypes.guess_type(f)[0] or "").startswith("image/")]
        args = ("const key=" + json.dumps(key) + ";const expected=" + json.dumps([Path(f).name for f in files]) +
                ";const imageNames=" + json.dumps(images) +
                ";const singleImage=" + json.dumps(len(files) == 1 and
                    (mimetypes.guess_type(files[0])[0] or "").startswith("image/")) +
                ";const text=" + json.dumps(text.replace("\r\n", "\n").strip()) + ";")
        args += r"""
            function sameImage(draft){
                return draft.previewImage && chips.length===1 && previewImage(chips[0])===draft.previewImage;
            }
        """ + GEMINI_PREVIEW_ORDER + r"""
            function matchesPreview(){
                if(singleImage && chips.length===1 && previewImage(chips[0])){
                    const draft=window.__dailyWorkDeskOwnedDraft;
                    if(draft?.key===key && draft.editor===editor && draft.selectedFiles?.length===1 &&
                        draft.selectedFiles[0]===expected[0] && (!draft.previewImage || sameImage(draft))) return true;
                }
                return previewOrder()!==null;
            }"""
        verify = """
            if(!matchesPreview()) throw Error('Attachment preview mismatch');
            if(!editor || streaming) throw Error('Draft unavailable');"""
        if files:
            for attempt in range(40):
                preview = self.evaluate(target, GEMINI_FORM + args +
                    "return !streaming && matchesPreview() ? 'DWD_VERIFIED' : 'DWD_WAIT';")
                if '"DWD_VERIFIED"' in preview.split('### Ran', 1)[0]:
                    break
                time.sleep(.25)
            else:
                if self.has_pending_upload(target, key):
                    return "工作台已选中文件，等待本轮附件预览"
                raise AttachmentUploadError("原页未出现完整的附件预览")
        if not resume_prepared:
            self.report_progress("text")
        self.evaluate(target, GEMINI_FORM + args + verify + GEMINI_DRAFT_MATCH + GEMINI_OWNED_DRAFT + """
            if (!owned || owned.key!==key || owned.editor!==editor) throw Error('Draft owner changed');
            if (expected.length && owned.selectedFiles?.length!==expected.length) throw Error('File selection not verified');
            if(owned.text!==null){
                if(!canResumePrepared(key,text)) throw Error('Draft changed');
                return;
            }
            if(editor.innerText!==owned.initialText) throw Error('Draft changed');
            owned.chips=chips.slice();
            owned.imageSources=chips.map(previewImage);
            if(singleImage && chips.length===1) owned.previewImage=previewImage(chips[0]);
            if(draftMatches(editor, text)){owned.text=text;return;}
            editor.focus();
            const selection=window.getSelection(), range=document.createRange();
            range.selectNodeContents(editor);
            selection.removeAllRanges();
            selection.addRange(range);
            if(!document.execCommand(text ? 'insertText' : 'delete', false, text)) throw Error('Cannot fill');
            owned.text=text;""")
        ready = GEMINI_FORM + args + verify + GEMINI_DRAFT_MATCH + GEMINI_OWNED_DRAFT + r"""
            if(!owned || owned.key!==key || owned.editor!==editor ||
                (expected.length && owned.selectedFiles?.length!==expected.length) ||
                (owned.previewImage ? !sameImage(owned) : chips.some(chip=>{
                    const i=owned.chips.indexOf(chip);
                    return i<0 || previewImage(chip)!==owned.imageSources[i];
                })))
                throw Error('Draft owner changed');
            if(!draftMatches(editor, text)) throw Error('Draft changed');
            const send=[...document.querySelectorAll('button')].filter(b=>b.getClientRects().length &&
                !b.disabled && b.getAttribute('aria-disabled')!=='true' &&
                (/^(发送|发送消息|发送提示|发送提示词|提交|Send|Send message|Send prompt|Submit)$/i.test((b.getAttribute('aria-label')||b.title||'').trim()) ||
                 (form.contains(b) && b.getAttribute('data-test-id')==='send-button')));
            if(send.length!==1) throw Error('Send button unavailable');
            const flags=singleImage && sameImage(owned) ? '1' : previewOrder().map((chip,i)=>{
                return imageNames.includes(expected[i]) && previewImage(chip) ? '1' : '0';
            }).join('');"""
        if settings:
            ready += MODEL_CHECK + "if(!matchesGeminiSettings(" + json.dumps(settings, ensure_ascii=False) + ")) " \
                "throw Error('Selected model or thinking level changed');"
        if claim_prepared:
            self.report_progress("claim")
            response = self.evaluate(target, ready + "return 'DWD_READY_'+flags+'_END';")
            match = re.search(r'"DWD_READY_([01]*)_END"', response.split('### Ran', 1)[0])
            if not match:
                raise RuntimeError("Cannot verify prepared attachments")
            flags = match.group(1)
            claim = claim_prepared(flags)
            if claim == "expired":
                self.release_owned_draft(target, key)
                return "超过 15 分钟未投递，已过期"
            if not claim:
                return "等待核对本轮领取状态"
            ready += "if(flags!==" + json.dumps(flags) + ") throw Error('Attachment changed');"
        self.report_progress("click")
        if not_clicked:
            result = self.evaluate(target, "let started=false;try{" + ready +
                                   "owned.selectionObserver.abort();owned.clicked=true;started=true;" +
                                   "send[0].click();return 'DWD_CLICKED';" +
                                   "}catch(error){if(started) throw error;return 'DWD_NOT_CLICKED';}")
            status = result.split('### Ran', 1)[0]
            if '"DWD_NOT_CLICKED"' in status:
                return not_clicked()
            if '"DWD_CLICKED"' not in status:
                raise RuntimeError("Cannot verify click outcome")
        else:
            self.evaluate(target, ready + "owned.clicked=true;owned.selectionObserver.abort();send[0].click();")
        self.report_progress("receipt")
        return "已点击发送，等待原对话消息回执"


# Quill inserts paragraph breaks and can automatically wrap public URLs in links.
GEMINI_DRAFT_MATCH = r'''
    function draftMatches(editor, text) {
        const expected = text.replace(/\r\n/g, '\n');
        function matchesTextOrAutoLink(n){
            if(n.nodeType===Node.TEXT_NODE) return true;
            if(n.nodeName!=='A' || ![...n.childNodes].every(child=>child.nodeType===Node.TEXT_NODE)) return false;
            try {
                const visible=new URL(n.textContent), destination=new URL(n.href);
                return /^(http|https):$/.test(visible.protocol) && !visible.username && !visible.password &&
                    visible.href===destination.href;
            } catch(error) { return false; }
        }
        if (!editor.querySelector('a') && editor.innerText.replace(/\r\n/g, '\n') === expected) return true;
        const lines = [...editor.childNodes];
        if (!lines.length || !lines.every(p => p.nodeName === 'P' &&
            ([...p.childNodes].every(matchesTextOrAutoLink) ||
             (p.childNodes.length === 1 && p.firstChild.nodeName === 'BR')))) return false;
        return lines.map(p => p.textContent).join('\n') === expected;
    }
'''

GEMINI_PREVIEW_REMOVE = r'''
    function previewRemoveControls(files, scope){
        const controls=files.map(chip=>{
            const slot=chip.closest('.file-preview-container,uploader-file-preview,.file-preview') || chip.parentElement;
            if(!slot || slot.closest('user-query,model-response,[aria-hidden=true]') ||
                (scope && (!scope.contains(chip) || !scope.contains(slot)))) return null;
            const buttons=[...slot.querySelectorAll('button')].filter(b=>b.getClientRects().length &&
                !b.disabled && b.getAttribute('aria-disabled')!=='true' &&
                /^(移除|删除|关闭)(?:文件|附件)?|^(Remove|Close)\b/i.test(b.getAttribute('aria-label') || b.title || ''));
            return buttons.length===1 ? buttons[0] : null;
        });
        return controls.some(b=>!b) || new Set(controls).size!==files.length ? null : controls;
    }
'''

GEMINI_OWNED_DRAFT = r'''
    const owned=window.__dailyWorkDeskOwnedDraft;
    function canResumeUpload(key){
        return !!key && owned?.key===key && !!editor && owned.editor===editor && !owned.clicked && !streaming &&
            owned.text===null && editor.innerText===owned.initialText && owned.selectedFiles?.length>0;
    }
    function canResumePrepared(key,text){
        return !!key && owned?.key===key && !!editor && owned.editor===editor && !owned.clicked && !owned.released &&
            !streaming && owned.text===text && draftMatches(editor,text);
    }
    function attributableChips(){
        if(!owned) return [];
        const names=chips.map(chipName);
        return chips.filter((chip,i)=>owned.chips.includes(chip) ||
            (owned.dailyVerifiedChips || []).some(x=>x.src ? x.src===previewImage(chip) : x.chip===chip) ||
            (owned.previewImage && previewImage(chip)===owned.previewImage) ||
            (owned.selectedFiles?.filter(name=>name===names[i]).length===1 &&
             names.filter(name=>name===names[i]).length===1));
    }
    function canReleaseOwned(){
        return !!owned && !!editor && owned.editor===editor && !owned.clicked && !streaming &&
            (owned.text===null ? editor.innerText===owned.initialText : draftMatches(editor,owned.text)) &&
            (owned.text!==null || attributableChips().length>0);
    }
    function releaseOwned(keepOwner=false){
        if(!canReleaseOwned()) return false;
        const ownChips=attributableChips();
        if(keepOwner && (ownChips.length!==chips.length || owned.selectedFiles?.length===0)) return false;
        const controls=previewRemoveControls(ownChips);
        if(!controls) return false;
        if(owned.text!==null){
            editor.focus();
            const selection=window.getSelection(), range=document.createRange();
            range.selectNodeContents(editor);
            selection.removeAllRanges();
            selection.addRange(range);
            const initialText=owned.initialText.trim() ? owned.initialText : '';
            if(!document.execCommand(initialText ? 'insertText' : 'delete',false,initialText)) return false;
        }
        controls.forEach(b=>b.click());
        if(keepOwner){
            owned.released=true;
            owned.text=null;
            owned.chips=ownChips;
            owned.selectedFiles=null;
            owned.initialText=editor.innerText;
        }else{
            owned.selectionObserver.abort();
            delete window.__dailyWorkDeskOwnedDraft;
        }
        return true;
    }
'''

GEMINI_FORM = """
    const editors=[...document.querySelectorAll('rich-textarea [contenteditable],.ql-editor[contenteditable],[contenteditable][role=textbox]')]
      .filter(n=>n.isContentEditable && n.getClientRects().length && !n.closest('user-query,model-response,[aria-hidden=true]'));
    const textboxes=editors.filter(n=>n.getAttribute('role')==='textbox');
    const editor=textboxes.length===1 ? textboxes[0] : editors.length===1 ? editors[0] : null;
    let form=editor && editor.closest('input-area-v2,input-area,form,.input-area-container,.input-area,chat-input');
    if(!form && editor){
      for(let p=editor.parentElement;p && p!==document.body && !p.querySelector('user-query,model-response');p=p.parentElement){
        if(p.querySelector('button,[role=button]')) {form=p;break;}
      }
    }
    const slots=[...(form || document).querySelectorAll('.file-preview-container')].filter(n=>n.getClientRects().length &&
        !n.closest('user-query,model-response,[aria-hidden=true]'));
    const modernChips=[...(form || document).querySelectorAll('gem-attachment,.gem-attachment')].filter(n=>n.getClientRects().length &&
        !n.closest('user-query,model-response,[aria-hidden=true]'));
    const chips=[...slots,...modernChips.filter(n=>!slots.some(slot=>slot.contains(n)||n.contains(slot)))];
    if(!chips.length && form){
        const labels=[...form.querySelectorAll('[data-file-name],.file-preview .file-name,.file-preview-container .file-name')]
            .filter(n=>n.getClientRects().length && !n.closest('[aria-hidden=true]'));
        chips.push(...labels.filter(n=>!labels.some(parent=>parent!==n && parent.contains(n))));
    }
    const previewImage=n=>{
        const img=n.querySelector('img.gem-attachment-style-img');
        return img && img.getClientRects().length ? img.currentSrc || img.src : "";
    };
    const chipName=n=>{
        const owner=n.tagName==='GEM-ATTACHMENT' ? n.parentElement : n;
        const tooltip=(owner.getAttribute('aria-describedby')||'').split(/\s+/)
            .map(k=>document.getElementById(k)?.textContent.trim()).filter(Boolean).join(' ');
        return tooltip || n.getAttribute('data-file-name') || n.querySelector('.file-name,.mat-mdc-chip-action--primary')?.innerText.trim() || n.innerText.trim();
    };
    if(!form) throw Error('Cannot verify composer');
    const streaming=[...document.querySelectorAll('button')].some(b=>b.getClientRects().length &&
       /^(停止回答|停止生成|停止响应|停止回复|Stop generating|Stop response)$/i.test(b.getAttribute('aria-label') || b.title || ''));
"""


def decode_extraction(raw):
    found = re.search(r"DWD_SHARED_JSON_([A-Za-z0-9+/=]+)", raw)
    if not found:
        raise ValueError("Could not parse the read-only message list")
    return json.loads(base64.b64decode(found.group(1), validate=True).decode("utf-8"))


def check_target(model, target):
    parsed = urlsplit(target)
    paths = {"Gemini": ("gemini.google.com", r"/app/[a-zA-Z0-9_-]+"),
             "DeepSeek": ("chat.deepseek.com", r"/a/chat/s/[a-zA-Z0-9_-]+")}
    host, pattern = paths[model]
    if parsed.scheme != "https" or parsed.netloc != host or parsed.query or parsed.fragment or not re.fullmatch(pattern, parsed.path):
        raise ValueError("Unexpected conversation route")


def same_gemini_conversation(url, target):
    try:
        parsed = urlsplit(url)
    except ValueError:
        return False
    return (parsed.scheme == "https" and parsed.netloc == "gemini.google.com" and not parsed.fragment
            and "https://gemini.google.com" + parsed.path in (target, target + "/"))


def gemini_location_guard(expression, target):
    return ("const boundUrl=new URL(" + expression + ");"
            "if(boundUrl.username || boundUrl.password || boundUrl.hash || "
            "boundUrl.origin + boundUrl.pathname.replace(/\\/$/, '') !== " + json.dumps(target) +
            ") throw Error('Bound tab moved');")


def snapshot(reader, model, target):
    from hashlib import sha256
    check_target(model, target)
    observed = reader.extract(target)
    if observed.get("url") != target:
        return {"Thread": target, "State": "等待原生会话登录或地址核对", "Messages": []}
    if not observed.get("recognized"):
        return {"Thread": target, "State": "等待原生会话历史载入或消息识别", "Messages": []}
    occurrences = defaultdict(int)
    result = []
    for i, n in enumerate(observed.get("output", [])):
        prompt = None
        if model == "Gemini" and n["Author"] == "Gemini":
            if n.pop("PromptIndex", None) != i - 1 or not result or result[-1]["Author"] != "用户":
                raise ValueError("Gemini answer has no exact prompt in the same turn")
            prompt = result[-1]["Id"]
            n["QuestionId"] = prompt
        if not n.get("Id"):
            payload = n["Author"] + "\x1f" + n["Text"]
            if prompt:
                payload += "\x1f" + prompt
            digest = sha256(payload.encode("utf-8")).hexdigest()[:24]
            occurrences[digest] += 1
            n["Id"] = digest + ":" + str(occurrences[digest])
        else:
            n["Id"] = n["Author"] + ":" + n["Id"]
        result.append(n)
    if observed.get("active") and not observed.get("excludedPartial") and result and result[-1]["Author"] == model:
        result.pop()  # Only ingest completed web replies.
    if model == "Gemini" and len({n["Id"] for n in result}) != len(result):
        # The history scroller can render overlapping copies of the same native turns.
        # Never choose between conflicting user instructions or attach an orphaned reply.
        unique, conflicts = {}, set()
        for row in result:
            key = row["Id"]
            previous = unique.setdefault(key, row)
            if any(row.get(field) != previous.get(field) for field in ("Text", "QuestionId", "AttachmentNames", "ImageCount")):
                conflicts.add(key)
        if conflicts:
            observed["receiptHistorySafe"] = False
        result = [row for key, row in unique.items()
                  if key not in conflicts and row.get("QuestionId") not in conflicts]
        if not result:
            return {"Thread": target, "State": "等待核对原页重复消息", "Messages": []}
    return {"Thread": target, "State": "生成中" if observed.get("active") else "已同步", "Messages": result,
            "ObservationOnly": observed.get("observationOnly", False),
            "GenerationProgress": observed.get("generation"),
            "ReceiptHistorySafe": observed.get("receiptHistorySafe", False),
            "ReceiptUnsafeThrough": observed.get("receiptUnsafeThrough"), "PageEpoch": observed.get("pageEpoch")}


def session_address(config, profile, executable):
    from hashlib import sha256
    identity = [os.path.normcase(os.path.realpath(p)) for p in (config, profile, executable)]
    root = Path(os.environ["LOCALAPPDATA"]) / "DailyWorkDesk" / "GeminiSession"
    # Keep the approved extension pipe. Only dedicated CDP has a versioned transport.
    protocol = "actions-v3" if is_default_chrome(profile) else "actions-v8"
    digest = sha256(json.dumps([protocol, str(root), *identity]).encode()).hexdigest()[:32]
    root.mkdir(parents=True, exist_ok=True)
    key_path = root / (digest + ".key")
    if not key_path.exists():
        with tempfile.NamedTemporaryFile(dir=root, delete=False) as f:
            f.write(os.urandom(32))
        try:
            os.link(f.name, key_path)
        except FileExistsError:
            pass
        finally:
            os.unlink(f.name)
    key = key_path.read_bytes()
    if len(key) != 32:
        raise ConfigurationError("Invalid local Gemini session key")
    return "\\\\.\\pipe\\DailyWorkDesk-Gemini-" + digest, key


def persistent_gemini(config, profile, request):
    from multiprocessing.connection import Client
    exe = request["executable"]
    address, key = session_address(config, profile, exe)
    try:
        client = Client(address, family="AF_PIPE", authkey=key)
    except FileNotFoundError:
        # The session owns its MCP pipes. Restarting the desktop worker only closes this client.
        subprocess.Popen([sys.executable, __file__, "--gemini-session", config, profile, exe],
                         stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                         close_fds=True, creationflags=subprocess.CREATE_NO_WINDOW)
        end = time.monotonic() + 7
        while True:
            try:
                client = Client(address, family="AF_PIPE", authkey=key)
                break
            except FileNotFoundError:
                if time.monotonic() > end:
                    raise
                time.sleep(.12)
    with client:
        kind, item = "observe", "-"
        if request.get("openDaily"):
            kind = "open-daily"
            if request.get("verifyDailyOpen"):
                item = "verify-open"
            elif request.get("reopenAfterClose"):
                item = "after-close"
        elif request.get("connectDailyBackup"):
            kind = "connect-daily-backup"
        elif request.get("applySelection"):
            kind = "model"
        elif request.get("direct"):
            kind, item = "direct", request["direct"]["Id"]
        elif request.get("pending"):
            kind, item = "reply", request["pending"]["BatchId"]
        client.send_bytes(json.dumps([request["workId"], request["target"], kind, item]).encode())
        if not client.poll(60):
            raise TimeoutError("Gemini session did not reply")
        message = json.loads(client.recv_bytes(64 * 1024 * 1024))
        return message["reply"], message["status"]


def current_gemini_handler(module_path, executable):
    # Only the fixed installed workbench supplies its own embedded module, never the pipe client.
    from hashlib import sha256
    import types
    path = Path(module_path).resolve()
    source = path.read_bytes()
    expected = "ConversationWebReader-" + sha256(source).hexdigest().upper() + ".py"
    if path.name != expected or path.parent.name != "shared-conversations" or Path(executable).resolve().parent not in path.parents:
        raise ConfigurationError("Invalid workbench action module")
    module = types.ModuleType("dwd_gemini_actions")
    module.__file__ = str(path)
    exec(compile(source, str(path), "exec"), module.__dict__)
    return module


# Only equivalent, fully loaded background views can be discarded after Chrome restores a session.
RESTORED_VIEW = "async () => {" + GEMINI_FORM + """
    const turns = [...document.querySelectorAll('.conversation-container')];
    const history = turns.map(n => [n.id, n.querySelector('.query-text')?.textContent?.trim(),
        n.querySelector('model-response .markdown')?.textContent?.trim()]);
    const uploads = form.querySelector('file-preview, uploader-file-preview, [data-file-name], .file-preview, .file-preview-container, [aria-label*="移除文件"], [aria-label*="Remove file" i]');
    const busy = document.querySelector('pending-request,[data-is-streaming=true],[data-streaming=true]') ||
        [...document.querySelectorAll('[aria-busy=true]')].some(n => n.getClientRects().length);
    if (document.readyState !== 'complete' || !editor || !history.length || history.some(([id, q, a]) => !id || !q || !a))
        return null;
    const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(JSON.stringify(history)));
    return {history: Array.from(new Uint8Array(digest)), visible: document.visibilityState === 'visible', focused: document.hasFocus(),
        idle: !editor.textContent.trim() && !chips.length && !uploads && !streaming && !busy &&
            ![...form.querySelectorAll('input[type=file]')].some(n => n.files.length)};
}"""


def consolidate_restored_tabs(profile, target, matches):
    tabs = ExistingConversationTab(profile)
    states = {}
    for page in matches:
        address = page["url"]
        if address not in (target, target + "/"):
            return
        _, state = tabs.read(address, RESTORED_VIEW, exact=True, page_id=page["id"])
        if not state:
            return
        states[page["id"]] = state
    addresses = {page["id"]: page["url"] for page in matches}
    # Prefer the user's active work even if that tab is currently hidden.
    keep = max(states, key=lambda key: (not states[key]["idle"], states[key]["focused"], states[key]["visible"]))
    saved = states[keep]
    for key, state in states.items():
        if key == keep or state["focused"] or not state["idle"] or state["history"] != saved["history"]:
            continue
        if tabs.read(addresses[keep], RESTORED_VIEW, exact=True, page_id=keep)[1] != saved:
            return
        tabs.read(addresses[key], RESTORED_VIEW, exact=True, page_id=key, close_if=state)


def shared_gemini_page(profile, target, endpoint, tracking_directory):
    from hashlib import sha256
    host = urlsplit(endpoint).netloc
    pages = [p for p in local_debug_json(host, "/json/list") if p.get("type") == "page"]
    exact = [p for p in pages if p.get("url") in (target, target + "/")]
    if len(exact) > 1:
        consolidate_restored_tabs(profile, target, exact)
        pages = [p for p in local_debug_json(host, "/json/list") if p.get("type") == "page"]
        exact = [p for p in pages if p.get("url") in (target, target + "/")]
    if len(exact) > 1:
        raise ModelUnavailable("检测到 " + str(len(exact)) + " 个绑定原页，等待核对草稿和历史。")
    key = sha256((os.path.normcase(os.path.abspath(profile)) + "|" + target).encode()).hexdigest()
    tracking = Path(tracking_directory) / (key + ".json")
    if exact:
        tracking.unlink(missing_ok=True)
        return exact[0]

    try:
        saved = json.loads(tracking.read_text(encoding="utf-8"))
    except (FileNotFoundError, ValueError):
        saved = {}
    if not isinstance(saved, dict):
        saved = {}
    if saved.get("browser") == endpoint:
        pending = next((p for p in pages if p["id"] == saved.get("page")), None)

        if pending is not None:
            return pending
        started = saved.get("started")
        before = saved.get("before")
        if not saved.get("page") and isinstance(started, (int, float)) and isinstance(before, list) and (
                time.time() - started < 60 or any(p["id"] not in before for p in pages)):
            return None

    tracking.parent.mkdir(parents=True, exist_ok=True)
    def remember(record):
        stage = tracking.with_suffix("." + uuid4().hex + ".tmp")
        try:
            stage.write_text(json.dumps(record), encoding="utf-8")
            os.replace(stage, tracking)
        finally:
            stage.unlink(missing_ok=True)

    reservation = {"browser": endpoint, "before": [p["id"] for p in pages], "started": time.time()}
    remember(reservation)  # A lost CDP response can still have created a tab.
    page_id = background_chrome_target(endpoint, target)
    reservation["page"] = page_id
    remember(reservation)
    return {"id": page_id}


def ensure_dedicated_chrome(profile, background=False):
    if is_default_chrome(profile) or not Path(profile).is_dir():
        raise ModelUnavailable("请先配置已登录的专用 Chrome。")
    try:
        endpoint = profile_debug_endpoint(profile)
    except (OSError, ValueError):
        try:
            check_browser(profile)
        except BrowserNotRunning:
            candidates = [Path(root) / "Google" / "Chrome" / "Application" / "chrome.exe"
                          for root in (os.environ.get("ProgramFiles"), os.environ.get("ProgramFiles(x86)"),
                                       os.environ.get("LOCALAPPDATA")) if root]
            chrome = next((str(p) for p in candidates if p.is_file()), None)
            if chrome is None:
                raise ModelUnavailable("未找到 Chrome 安装入口。") from None
            startup = subprocess.STARTUPINFO() if background else None
            if startup is not None:
                startup.dwFlags |= subprocess.STARTF_USESHOWWINDOW
                startup.wShowWindow = 7  # SW_SHOWMINNOACTIVE
            subprocess.Popen([chrome, "--user-data-dir=" + profile, "--remote-debugging-address=127.0.0.1",
                              "--remote-debugging-port=0", "--restore-last-session"],
                             stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                             startupinfo=startup)
        endpoint = None
        deadline = time.monotonic() + 9
        while not endpoint and time.monotonic() < deadline:
            try:
                endpoint = profile_debug_endpoint(profile)
            except (OSError, ValueError):
                time.sleep(.2)
        if not endpoint:
            raise ModelUnavailable("专用 Chrome 未启用本机调试，请用专用入口重新启动。")
    return endpoint


def open_bound_original(profile, model, target, tracking_directory, background=False, prepared_endpoint=None):
    from hashlib import sha256
    check_target(model, target)
    if prepared_endpoint:
        try:
            endpoint = profile_debug_endpoint(profile)
        except (OSError, ValueError):
            endpoint = None
        if endpoint != prepared_endpoint:
            raise ModelUnavailable("专用 Chrome 已变化，等待重新核对原页")
    else:
        endpoint = ensure_dedicated_chrome(profile, background)
    host = urlsplit(endpoint).netloc
    key = sha256((os.path.normcase(os.path.abspath(profile)) + "|" + target).encode()).hexdigest()
    tracking = Path(tracking_directory) / (key + ".json")

    def matches():
        return [p for p in local_debug_json(host, "/json/list")
                if p.get("type") == "page" and p.get("url") in (target, target + "/")]

    # Session restore can publish existing tabs shortly after the port appears.
    age = time.time() - (Path(profile) / "DevToolsActivePort").stat().st_mtime
    restored = time.monotonic() + max(0, min(8, 8 - age))
    pages = matches()
    while not pages and time.monotonic() < restored:
        time.sleep(.25)
        pages = matches()
    client = build_opener(ProxyHandler({}), NoRedirect())
    if model == "Gemini":
        page = shared_gemini_page(profile, target, endpoint, tracking_directory)
        if page is None:
            raise ModelUnavailable("已请求打开绑定原页，等待载入或登录。")
    elif pages:
        page = pages[0]
    else:
        try:
            previous = json.loads(tracking.read_text(encoding="utf-8"))
        except (FileNotFoundError, ValueError):
            previous = {}
        page = (next((p for p in local_debug_json(host, "/json/list")
                      if p.get("type") == "page" and p.get("id") == previous.get("page")), None)
                if previous.get("browser") == endpoint else None)
        if page is None:
            tracking.parent.mkdir(parents=True, exist_ok=True)
            request = Request("http://" + host + "/json/new?" + quote(target, safe=""), method="PUT")
            with client.open(request, timeout=3) as response:
                page = json.loads(response.read(4096))
            stage = tracking.with_suffix("." + uuid4().hex + ".tmp")
            try:
                stage.write_text(json.dumps({"browser": endpoint, "page": page.get("id")}), encoding="utf-8")
                os.replace(stage, tracking)
            finally:
                if stage.exists():
                    stage.unlink()
    page_id = page.get("id", "")
    if not re.fullmatch(r"[A-Fa-f0-9]{32}", page_id):
        raise ModelUnavailable("未核对到专用 Chrome 的目标标签。")
    deadline = time.monotonic() + 5
    while True:
        current = matches()
        if model == "Gemini" and current:
            if len(current) > 1:
                shared_gemini_page(profile, target, endpoint, tracking_directory)
                current = matches()
            if len(current) == 1:
                page_id = current[0]["id"]
                break
            if len(current) > 1:
                raise ModelUnavailable("检测到多个绑定原页，等待核对草稿和历史。")
        elif any(item["id"] == page_id for item in current):
            break
        if time.monotonic() >= deadline:
            if not background:
                with client.open("http://" + host + "/json/activate/" + page_id, timeout=3):
                    pass
            raise ModelUnavailable("已打开专用 Chrome 标签。原对话仍在载入，或需要登录。")
        time.sleep(.2)
    if not background:
        with client.open("http://" + host + "/json/activate/" + page_id, timeout=3):
            pass
    try:
        tracking.unlink()
    except FileNotFoundError:
        pass


GEMINI_RECOVERY_VIEW = "async () => {" + GEMINI_FORM + """
    const visible=n=>n && n.getClientRects().length && !n.closest('[hidden],[aria-hidden=true]') &&
        !['hidden','collapse'].includes(getComputedStyle(n).visibility);
    const last=[...document.querySelectorAll('.conversation-container')].filter(visible).at(-1);
    const query=last?.querySelector('user-query .query-text');
    const response=last?.querySelector('model-response,dual-model-response');
    const busy='pending-request,[data-is-streaming=true],[data-streaming=true],[aria-busy=true]';
    const pending=[...document.querySelectorAll('pending-request')].some(visible);
    const stop=[...document.querySelectorAll('button,[role=button]')].some(n=>visible(n) &&
        /^(停止回答|停止生成|停止响应|停止回复|Stop generating|Stop response|Stop)$/i.test(n.getAttribute('aria-label') || n.title || ''));
    const active=stop || !!response?.closest(busy) || [...(response?.querySelectorAll(busy)||[])].some(visible);
    const content=n=>{
        const copy=n.cloneNode(true);
        copy.querySelectorAll('button,svg,mat-icon,[role=button],[aria-hidden=true],[hidden],time').forEach(child=>child.remove());
        return (copy.textContent||'').trim();
    };
    const bodies=[...(response?.querySelectorAll('message-content')||[])].filter(visible);
    const answers=(bodies.length ? bodies : [...(response?.querySelectorAll('.markdown,.response-content')||[])].filter(visible))
        .map(content).filter(Boolean);
    const thinking=[...(response?.querySelectorAll('model-thoughts,.thoughts-content,[data-testid="thinking"],[data-testid="reasoning"]')||[])]
        .filter(visible).map(content).filter(Boolean);
    const actions=response?.tagName==='DUAL-MODEL-RESPONSE'
        ? [...response.querySelectorAll('response-selection-panel')].filter(visible)
            .filter(panel=>[...panel.querySelectorAll('button.select-button')].some(button=>visible(button) && !button.disabled)).length===2
        : [...(response?.querySelectorAll('response-footer,message-actions,.response-footer,[data-testid="response-actions"]')||[])].some(visible);
    const hasAnswer=answers.length>0;
    const complete=hasAnswer && actions && !active && !pending;
    const refused=[...(response?.querySelectorAll('response-error,[role=alert],[data-test-id*="response-error"]')||[])].some(n=>
        visible(n) && /^(?:无法(?:生成|显示|提供)(?:此|该)?(?:回复|回答)|Unable to (?:generate|display|provide) (?:a |this |the )?response)(?:[。.!！]|$)/i.test(n.innerText.trim()));
    const turn=visible(query) && !query.closest('pending-request') && /^[a-f0-9]{8,64}$/i.test(last.id) ? last.id : null;
    const message=JSON.stringify([turn,query?.innerText||'',answers,thinking]);
    const hash=Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',new TextEncoder().encode(message))));
    const blocked=[...document.querySelectorAll('[role=dialog],[role=menu]')].some(visible);
    const files=[...form.querySelectorAll('input[type=file]')].some(n=>n.files?.length);
    const hasDraft=!!editor && (!!editor.innerText.trim() || chips.length>0 || files);
    return {turn,active,hasAnswer,complete,refused,hash,hasDraft,
        safe:!!editor && !hasDraft && !pending && !blocked};
}"""


def chrome_browser_command(endpoint, method, params):
    import websocket
    try:
        ws = websocket.create_connection(endpoint, timeout=4, suppress_origin=True, http_no_proxy=["127.0.0.1"])
        try:
            ws.send(json.dumps({"id": 1, "method": method, "params": params}))
            result = json.loads(ws.recv())
            if result.get("id") != 1 or "result" not in result:
                raise RuntimeError("没有取得浏览器操作回执")
            return result["result"]
        finally:
            ws.close(timeout=1)
    except websocket.WebSocketException as exc:
        raise RuntimeError("专用 Chrome 调试连接中断") from exc


def background_chrome_target(endpoint, url):
    result = chrome_browser_command(endpoint, "Target.createTarget", {"url": url, "background": True})
    target_id = result.get("targetId", "")
    if not re.fullmatch(r"[a-fA-F0-9]{32}", target_id):
        raise RuntimeError("没有取得新标签的浏览器回执")
    return target_id


def reopen_faulted_gemini_tab(reader, profile, target, page, state, tabs, tracking_directory):
    endpoint = profile_debug_endpoint(profile)
    if endpoint != reader.debug_endpoint:
        return "专用 Chrome 连接已变化，等待重新核对"
    host = urlsplit(endpoint).netloc

    def pages():
        return [p for p in local_debug_json(host, "/json/list") if p.get("type") == "page"]

    current = pages()
    if [p["id"] for p in current if p.get("url") in (target, target + "/")] != [page["id"]]:
        return "Gemini 标签已变化，等待重新核对"
    # Keep the Chrome process alive if the faulted tab is its last page.
    spare = background_chrome_target(endpoint, "about:blank") if len(current) == 1 else None
    try:
        tabs.read(target, GEMINI_RECOVERY_VIEW, exact=True, page_id=page["id"], recovery_close_if=state, allow_slash=True)
    except TabNotObservable:
        pass  # Chrome may close the socket with the tab.
    try:
        for _ in range(20):
            current = pages()
            if not any(p["id"] == page["id"] for p in current):
                break
            time.sleep(.15)
        else:
            return "自动重连前原页状态已变化，等待核对"
        reopened = shared_gemini_page(profile, target, endpoint, tracking_directory)
        reader.close()  # Next broker request reconnects the Playwright process to the same Chrome profile.
        return ("已自动重开 Gemini 原对话，等待核对历史和回执" if reopened else
                "已关闭故障标签，等待已请求的 Gemini 原页载入")
    finally:
        if spare is not None:
            try:
                remaining = pages()
                if len(remaining) > 1 and any(p["id"] == spare and p.get("url") == "about:blank" for p in remaining):
                    chrome_browser_command(endpoint, "Target.closeTarget", {"targetId": spare})
            except (OSError, ValueError, RuntimeError):
                pass  # Failure to close our blank page cannot change the recovered chat status.


def gemini_recovery_history(markers, limit):
    attempts, legacy = set(), []
    for marker in markers:
        if marker.exists():
            legacy.append(float(marker.read_text(encoding="ascii")))
        for number in range(1, limit + 1):
            attempt = marker.with_suffix("." + str(number))
            if attempt.exists():
                attempts.add((number, float(attempt.read_text(encoding="ascii"))))
    # Both the workbench request and its native turn may identify the same restart.
    # Older builds wrote at most one restart with no numbered suffix.
    stamps = [stamp for _, stamp in attempts] + ([max(legacy)] if legacy else [])
    # A numbered record on a newly linked turn carries the earlier request's count forward.
    count = max(len(stamps), max((number for number, _ in attempts), default=0))
    return count, max(stamps, default=None)


def browser_action_status(error):
    # The broker can keep a Reader from the installed module before a hot update.
    if isinstance(error, BrowserActionError):
        return str(error)
    if str(error) == LEGACY_UNCONFIRMED_BROWSER_ACTION:
        return UNCONFIRMED_BROWSER_ACTION
    if type(error).__name__ == "BrowserActionError" and re.fullmatch(
            re.escape(UNCONFIRMED_BROWSER_ACTION) + r"(?: · browser_[a-z_]+(?: · 文件选择器占用)?)?", str(error)):
        return str(error)
    if isinstance(error, TimeoutError):
        return "网页操作超时，等待核对原页"
    return None


def gemini_recovery_markers(request, keys):
    from hashlib import sha256
    folder = Path(request["executable"]).parent / "data" / "shared-conversations" / "gemini-tab-recovery"
    prefix = request["workId"] + "|" + request["target"] + "|"
    return [folder / sha256((prefix + key).encode()).hexdigest() for key in keys]


def record_gemini_recovery(markers, number):
    stamp = str(time.time())
    for marker in markers:
        marker.parent.mkdir(parents=True, exist_ok=True)
        try:
            with marker.with_suffix("." + str(number)).open("x", encoding="ascii") as record:
                record.write(stamp)
        except FileExistsError:
            return False
    return True


def recover_offline_dedicated(profile, request, first_seen):
    if expired_direct_receipt_only(request):
        return "请求已过期，仅核对原页回执"
    fallback_limit = request.get("dailyBackupAfterRetries")
    if not request.get("autoReconnect") or not fallback_limit or fallback_send_request(request) is None:
        return "等待工作台恢复专用 Chrome 本机直连"
    direct, pending = request.get("direct"), request.get("pending")
    key = "request:" + direct["Id"] if direct else "return:" + pending["BatchId"]
    markers = gemini_recovery_markers(request, [key])
    count, last_attempt = gemini_recovery_history(markers, request["autoReconnectLimit"])
    if count >= fallback_limit:
        return DAILY_FALLBACK_READY
    interval = request["autoReconnectIntervalSeconds"]
    if time.monotonic() - first_seen < interval or (last_attempt is not None and time.time() - last_attempt < interval):
        return "等待工作台恢复专用 Chrome 本机直连"
    if record_gemini_recovery(markers, count + 1):
        try:
            ensure_dedicated_chrome(profile, background=True)
        except (BrowserNotRunning, OSError, RuntimeError, subprocess.SubprocessError):
            pass
        return "已尝试恢复专用 Chrome（第 " + str(count + 1) + "/" + str(fallback_limit) + " 次）"
    return "等待核对专用 Chrome 恢复记录"


def daily_recovery_item(request):
    if request.get("direct"):
        return "direct:" + request["direct"]["Id"]
    if request.get("pending"):
        return "reply:" + request["pending"]["BatchId"]
    return None


def expired_direct_receipt_only(request):
    direct = request.get("direct") or {}
    deadline = direct.get("SendDeadlineMilliseconds")
    return not direct.get("QuestionId") and isinstance(deadline, int) and time.time() * 1000 >= deadline


def daily_history_checkpoint(request, key):
    return gemini_recovery_markers(request, ["daily:" + key])[0].with_suffix(".history")


DAILY_GENERIC_REFUSAL = re.compile(
    r"(?:我是(?:一个)?语言模型[，,]这超出了我的设计用途|"
    r"我只是(?:一个)?语言模型[，,]不具备这方面的信息或能力[，,]因此没法帮到你|"
    r"身为(?:一个)?语言模型[，,]我没办法提供这方面的帮助)[。！!]?"
)


def consecutive_daily_refusal(reader, target, page):
    if not page or page.get("Thread") != target or page.get("State") != "已同步":
        return None
    rows = page.get("Messages") or []
    if not hasattr(reader, "daily_refusals"):
        reader.daily_refusals = {}
    observations = reader.daily_refusals

    def refusal(pair):
        if len(pair) != 2:
            return None
        question, answer = pair
        q, a = question.get("Id", ""), answer.get("Id", "")
        if (question.get("Author") == "用户" and answer.get("Author") == "Gemini" and
                re.fullmatch(r"用户:[a-fA-F0-9]{8,64}", q) and answer.get("QuestionId") == q and
                re.fullmatch(r"Gemini:r_[a-fA-F0-9]{8,64}", a) and
                DAILY_GENERIC_REFUSAL.fullmatch("".join(answer.get("Text", "").split()))):
            return (q, a)
        return None

    current = refusal(rows[-2:])
    if not current:
        if rows and rows[-1].get("Author") == "Gemini":
            observations.pop(target, None)
        return None
    # Gemini can replace the container ID as well as the answer ID on a redo.
    # A matching question and attachment list, immediately after the same native
    # turn, identifies that slot without relying on a scroll-relative index.
    from hashlib import sha256
    preceding = rows[-3].get("Id") if len(rows) >= 3 else None
    question = rows[-2]
    slot = (preceding, sha256(json.dumps([question.get("Text"), question.get("AttachmentNames"),
                                         question.get("ImageCount")], ensure_ascii=False).encode()).digest())
    previous, previous_slot, consecutive = observations.get(target, (None, None, False))
    if previous != current:
        consecutive = bool((previous and (previous[0] == current[0] or (preceding and slot == previous_slot)))
                           or refusal(rows[-4:-2]))
        observations[target] = (current, slot, consecutive)
    return current if consecutive else None


def daily_history_gate(request, page):
    key = daily_recovery_item(request)
    if not key or not request.get("preferDaily"):
        return None
    checkpoint = daily_history_checkpoint(request, key)
    if not checkpoint.exists():
        return None
    ticket = request.get("direct") or request["pending"]
    if ticket.get("Anchor") or ticket.get("QuestionId"):
        return None  # The existing claim handler only reconciles the original receipt.
    rows = [row for row in page["Messages"] if row["Author"] == "用户"]
    anchor = checkpoint.read_text(encoding="utf-8")
    if (page.get("State") != "已同步" or not page.get("ReceiptHistorySafe") or not rows
            or (anchor and anchor not in [r["Id"] for r in rows])):
        return "重连后等待核对原页历史与附件"
    start = next((i for i, row in enumerate(rows) if row["Id"] == anchor), 0)
    ordinal = rows[start].get("ReceiptOrdinal")
    unsafe = page.get("ReceiptUnsafeThrough")
    if not isinstance(ordinal, int) or not isinstance(unsafe, int) or unsafe >= ordinal:
        return "重连后原页历史尚有未识别的消息，等待核对"
    normalize = lambda text: " ".join(text.split())
    expected = {normalize(ticket["Text"])}
    if ticket.get("ReceiptAlternateText"):
        expected.add(normalize(ticket["ReceiptAlternateText"]))
    owners = request.get("recoveryRequestIds") or {}
    returns = request.get("recoveryReturnIds") or {}
    def belongs_elsewhere(row_id):
        return ((owners.get(row_id) and ticket.get("Id") not in owners[row_id])
                or (returns.get(row_id) and ticket.get("BatchId") not in returns[row_id]))
    # The pre-recovery anchor and native turns already assigned to older requests cannot be a new delivery.
    if any(normalize(row["Text"]) in expected and not belongs_elsewhere(row["Id"])
           for row in rows[start + bool(anchor):]):
        return "重连后原页已有相同正文，等待核对附件和原生回执"
    return None


def daily_recovery_probe(key):
    # Capture answer progress and verify ownership of any draft before touching this tab.
    return ("async () => {" + GEMINI_FORM + GEMINI_OWNED_DRAFT +
            "const state=await (" + GEMINI_RECOVERY_VIEW + ")();const key=" + json.dumps(key) + ";" + """
        const inputs=[...document.querySelectorAll('input[type=file]')].filter(n=>n.files?.length);
        const prepared=owned && owned.key===key && owned.editor===editor && !owned.clicked && !owned.released &&
            owned.text===null && editor.innerText===owned.initialText && owned.selectedFiles===null && !chips.length && !inputs.length;
        const ours=(prepared || canResumeUpload(key)) && (!owned.initialText.trim() || owned.replaceText===true) &&
            attributableChips().length===chips.length && inputs.every(n=>[...n.files].every(
                f=>owned.expectedFiles.some(([name,size])=>name===f.name && size===f.size)));
        const busy=streaming || state.active || [...document.querySelectorAll(
            'pending-request,[data-is-streaming=true],[data-streaming=true]')].some(n=>n.getClientRects().length);
        const overlays=[...document.querySelectorAll('[role=dialog],[role=menu]')].filter(n=>
            n.getClientRects().length && !n.closest('[hidden],[aria-hidden=true]') &&
            getComputedStyle(n).visibility==='visible');
        const fileActions=[...document.querySelectorAll('[role=menuitem]')].filter(n=>n.getClientRects().length &&
            [n.innerText,n.getAttribute('aria-label')].some(s=>/^(上传文件|Upload files?)(?:[。.].*)?$/i.test((s||'').trim())));
        const uploadMenu=ours && fileActions.length===1 && overlays.length>0 &&
            overlays.every(n=>n.getAttribute('role')==='menu' && n.contains(fileActions[0]));
        const modal=overlays.length>0 && !uploadMenu;
        const last=[...document.querySelectorAll('.conversation-container')].filter(n=>n.getClientRects().length).at(-1);
        const replies=[...(last?.querySelectorAll('[id^="model-response-message-contentr_"]')||[])].filter(n=>n.getClientRects().length);
        const answerId=replies.length===1 ? replies[0].id.slice('model-response-message-content'.length) : null;
        return {epoch:performance.timeOrigin,turn:state.turn,answerId,hash:state.hash,busy,modal,ours,
            safe:!busy && !modal && !!editor && ((state.safe && !inputs.length) || ours),
            emptyComposer:!!editor && !state.hasDraft && !modal && !inputs.length,
            overlays:overlays.map(n=>[n.tagName,n.getAttribute('role'),n.getAttribute('aria-label')||''].join('/').slice(0,70)),
            uploadMenu,previews:chips.map(chipName),
            progress:[...form.querySelectorAll('progress,[role=progressbar]')].map(n=>n.value ?? n.getAttribute('aria-valuenow'))};
    }""")


def reread_stalled_daily_reply(reader, request, reply):
    direct = request.get("direct") or {}
    writing = reply.get("GenerationProgress") or {}
    question = direct.get("QuestionId")
    receipt_at = direct.get("ReceiptAt")
    if (not question or not isinstance(receipt_at, int) or not writing.get("turn") or
            "用户:" + writing["turn"] != question or writing.get("chars") != 0 or
            writing.get("thinkingChars") != 0 or not writing.get("streaming") or
            time.time() - receipt_at < request["autoReconnectIntervalSeconds"] or
            getattr(reader, "opened_bound_conversations", None) is None):
        return None
    target = request["target"]
    key = "reply-read:" + direct["Id"]
    markers = gemini_recovery_markers(request, ["daily:" + key])
    count, _ = gemini_recovery_history(markers, request["autoReconnectLimit"])
    if count:
        return "回执已确认，已重开原页核对回复，继续保留本轮"
    channel = BoundGeminiCommand(reader)
    if not channel.select(target):
        return None
    probe = daily_recovery_probe(key)
    encoded = channel.evaluate(target, "return (" + probe + ")().then(v=>'DWD_SHARED_JSON_'+btoa(unescape(encodeURIComponent(JSON.stringify(v)))));")
    state = decode_extraction(encoded)
    if not state.get("emptyComposer") or state.get("turn") != writing["turn"]:
        return None
    if not hasattr(reader, "daily_reply_stalls"):
        reader.daily_reply_stalls = {}
    identity = (target, key)
    now = time.monotonic()
    prior = reader.daily_reply_stalls.get(identity)
    if prior is None or prior[0] != state:
        reader.daily_reply_stalls[identity] = (state, now)
        return "回执已确认，核对原页生成是否还有进展"
    if now - prior[1] < 20 or not record_gemini_recovery(markers, 1):
        return "回执已确认，核对原页生成是否还有进展"
    code = ("async page=>{" + gemini_location_guard("page.url()", target) +
            "const state=await page.evaluate(" + probe + ");if(JSON.stringify(state)!==JSON.stringify(" +
            json.dumps(state, ensure_ascii=False) + "))return 'DWD_CHANGED';await page.close();return 'DWD_CLOSED';}")
    result = reader.tool("browser_run_code_unsafe", {"code": code}).split("### Ran", 1)[0]
    if '"DWD_CLOSED"' not in result:
        return "回执已确认，原页状态发生变化，继续核对回复"
    reader.opened_bound_conversations.discard(target)
    channel.select(target, open_missing=True)
    reader.daily_reply_stalls.pop(identity, None)
    return "回执已确认，已重开原页核对空转的回复"


def reconnect_daily_if_stalled(reader, request, reply, status):
    if not request.get("preferDaily") or not request.get("autoReconnect") or expired_direct_receipt_only(request):
        return None
    if (reply or {}).get("State") == "生成中":
        return reread_stalled_daily_reply(reader, request, reply)
    target = request["target"]
    if not hasattr(reader, "daily_unreadable"):
        reader.daily_unreadable = {}
    refusal = None if daily_recovery_item(request) else consecutive_daily_refusal(reader, target, reply)
    key = daily_recovery_item(request)
    if refusal:
        key = "refusal:" + refusal[0]
    if not key:
        if (reply or {}).get("State") in ("生成中", "已同步"):
            reader.daily_unreadable.pop((request["workId"], target), None)
        return None
    if not hasattr(reader, "daily_stalls"):
        reader.daily_stalls = {}
    stalls = reader.daily_stalls
    identity = (target, key)
    connection_key = request["workId"], target
    reason = status or ""
    history_wait = (reply or {}).get("State") == "等待原生会话历史载入或消息识别"
    direct = request.get("direct") or {}
    receipt_wait = reason == "等待核对本轮原页消息" and direct.get("Anchor")
    waiting = history_wait or receipt_wait or reason.startswith((UNCONFIRMED_BROWSER_ACTION, "网页操作超时", "原页操作待核对",
        "等待原页空闲", "附件上传失败，未点击发送", "工作台已选中文件，等待本轮附件预览",
        "等待原页输入框就绪", "Gemini 原对话当前无法选中"))
    if (not waiting and not refusal) or (reply or {}).get("State") == "生成中":
        stalls.pop(identity, None)
        if (reply or {}).get("State") in ("生成中", "已同步"):
            reader.daily_unreadable.pop(connection_key, None)
        return None
    channel = BoundGeminiCommand(reader)
    if getattr(reader, "opened_bound_conversations", None) is None:
        stalls.pop(identity, None)
        return None
    probe = daily_recovery_probe(key)
    try:
        if not channel.select(target):
            return channel.selection_status()
        data = channel.evaluate(target, "return (" + probe + ")().then(v=>'DWD_SHARED_JSON_'+btoa(unescape(encodeURIComponent(JSON.stringify(v)))));")
        state = decode_extraction(data)
    except (RuntimeError, TimeoutError, OSError, ValueError) as exc:
        detail = browser_action_status(exc) or "原页状态读取失败"
        now = time.monotonic()
        since, tickets = reader.daily_unreadable.setdefault(connection_key, (now, set()))
        tickets.add(key)
        interval = request["autoReconnectIntervalSeconds"]
        elapsed = int(now - since)
        if elapsed < interval:
            return f"{detail} · 绑定原页连续无法读取 {elapsed}/{interval} 秒"
        markers = gemini_recovery_markers(request, ["daily-control:" + key])
        limit = request["autoReconnectLimit"]
        count, last = gemini_recovery_history(markers, limit)
        if count >= limit:
            return f"{detail} · 本轮日常 Chrome 控制连接已重试 {limit} 次"
        if last is not None and time.time() - last < interval:
            return detail + " · 等待重新核对绑定原页"
        if expired_direct_receipt_only(request) or not record_gemini_recovery(markers, count + 1):
            return detail + " · 等待重新核对绑定原页"
        for ticket in tickets:
            daily_history_checkpoint(request, ticket).touch(exist_ok=True)
        # End just the MCP subprocess. The broker reattaches on its next request.
        # An unobservable page may be generating or may already have received the send.
        reader.close()
        return detail + " · 已断开控制连接，等待重新接入并核对原页历史和附件"
    reader.daily_unreadable.pop(connection_key, None)
    if refusal and ("用户:" + (state.get("turn") or ""), "Gemini:" + (state.get("answerId") or "")) != refusal:
        return None
    if not state["safe"] or state["busy"]:
        stalls.pop(identity, None)
        if state["busy"]:
            return "Gemini 正在输出，保留日常 Chrome 原页"
        return (reason + " · " + ("原页浮层 " + ",".join(state.get("overlays", [])) if state.get("modal") else "原页草稿待核对") +
                "；本轮附件归属" + ("已确认" if state.get("ours") else "待确认") +
                "，可见预览 " + str(len(state.get("previews", []))))
    now = time.monotonic()
    prior = stalls.get(identity)
    if not refusal and (prior is None or prior[0] != state):
        claimed_at = direct.get("ClaimedAt")
        # A still unchanged anchor can start the receipt timer from the
        # on-disk click claim. Any later visible activity starts a fresh wait.
        if prior is None and receipt_wait and isinstance(claimed_at, int) and "用户:" + (state.get("turn") or "") == direct["Anchor"]:
            prior = state, now - max(0, time.time() - claimed_at)
            stalls[identity] = prior
        else:
            stalls[identity] = state, now
            return None
    interval = request["autoReconnectIntervalSeconds"]
    if not refusal and now - prior[1] < interval:
        return (reason + " · 日常 Chrome 无进展 " + str(int(now-prior[1])) + "/" + str(interval) +
                " 秒，可见预览 " + str(len(state["previews"])))
    limit = request["autoReconnectLimit"]
    markers = gemini_recovery_markers(request, ["daily:" + key])
    count, last = gemini_recovery_history(markers, limit)
    if refusal and count:
        return "本次连续拒答已处理，保留原消息等待审阅"
    if count >= limit:
        return "本轮日常 Chrome 自动重连已达 " + str(limit) + " 次"
    if last is not None and time.time() - last < interval:
        return None
    if expired_direct_receipt_only(request) or not record_gemini_recovery(markers, count + 1):
        return None
    checkpoint = daily_history_checkpoint(request, key)
    if not refusal and not checkpoint.exists():
        checkpoint.write_text("用户:" + state["turn"] if state["turn"] else "", encoding="utf-8")
    # Recheck the exact Page immediately before closing; tab indices can change.
    code = ("async page=>{" + gemini_location_guard("page.url()", target) +
            "const v=await page.evaluate(" + probe + ");if(JSON.stringify(v)!==JSON.stringify(" +
            json.dumps(state, ensure_ascii=False) +
            "))return 'DWD_CHANGED';await page.close();return 'DWD_CLOSED';}")
    # Let the next broker call restore the page if closing it succeeds but its reply is lost.
    result = reader.tool("browser_run_code_unsafe", {"code": code})
    if "DWD_CLOSED" not in result.split("### Ran", 1)[0]:
        if refusal and "DWD_CHANGED" in result.split("### Ran", 1)[0]:
            markers[0].with_suffix("." + str(count + 1)).unlink(missing_ok=True)
        return "重连前原页状态已变化，重新核对"
    reader.opened_bound_conversations.discard(target)
    getattr(reader, "daily_open_attempts", {}).pop(target, None)
    if not refusal and isinstance(state.get("epoch"), (int, float)):
        checkpoint.with_suffix(".closed").write_text(str(state["epoch"]), encoding="utf-8")
    if not channel.select(target, open_missing=True, repair_external=True):
        return "已关闭日常 Chrome 故障标签，等待绑定原对话载入"
    stalls.pop(identity, None)
    if refusal:
        return "连续两次拒答，已重开日常 Chrome 绑定原对话，保留原消息和附件"
    return "已自动重开日常 Chrome 绑定原对话，等待核对历史和附件（第 " + str(count+1) + "/" + str(limit) + " 次）"


def automatically_reconnect_gemini(reader, request, reply, status):
    if expired_direct_receipt_only(request):
        return None
    profile = getattr(reader, "profile", None)
    if profile and is_default_chrome(profile) and request.get("preferDaily"):
        try:
            return reconnect_daily_if_stalled(reader, request, reply, status)
        except (OSError, ValueError, RuntimeError, TimeoutError):
            return "日常 Chrome 自动重连待核对"
    if not profile or not getattr(reader, "debug_endpoint", None) or is_default_chrome(profile):
        return None
    target = request["target"]
    if not hasattr(reader, "reconnect_observations"):
        reader.reconnect_observations = {}
    observations = reader.reconnect_observations
    if not request.get("autoReconnect") or request.get("applyModel"):
        for key in [key for key in observations if key[0] == target]:
            del observations[key]
        return None
    limit = request["autoReconnectLimit"]
    interval = request["autoReconnectIntervalSeconds"]
    reply = reply or {}
    direct = request.get("direct")
    pending = request.get("pending")
    direct_question = reply.get("DirectQuestion") or (direct or {}).get("QuestionId")
    waiting_to_send = direct and not direct.get("Anchor") and not direct_question
    request_key = ("request:" + direct["Id"] if direct else
                   "return:" + pending["BatchId"] if pending else None)
    observation_key = (target, request_key)
    send_fault = (status or "").startswith((UNCONFIRMED_BROWSER_ACTION, "网页操作超时", "Gemini 原对话当前无法选中",
                                            "附件上传失败，未点击发送", "工作台已选中文件，等待本轮附件预览"))
    pre_send = bool((waiting_to_send or pending) and
                    (send_fault or status in ("等待命令行识别唯一绑定原页", "等待原页输入框就绪")))
    unconfirmed = reply.get("DirectReceiptAbsent") and not reply.get("DirectMissingAttempt")
    known_turns = request.get("recoveryRequestIds") or {}
    known_returns = request.get("recoveryReturnIds") or {}
    generating = reply.get("State") == "生成中" or status == "Gemini 正在生成上一条回复"
    if not (pre_send or unconfirmed or direct_question or generating or known_turns or known_returns):
        observations.pop(observation_key, None)
        return None
    try:
        host = urlsplit(reader.debug_endpoint).netloc
        matches = [p for p in local_debug_json(host, "/json/list") if p.get("type") == "page" and
                   p.get("url") in (target, target + "/")]
        if len(matches) != 1:
            observations.pop(observation_key, None)
            return None
        tabs = ExistingConversationTab(profile)
        page = matches[0]
        _, state = tabs.read(target, GEMINI_RECOVERY_VIEW, exact=True, page_id=page["id"], allow_slash=True)
        if not state:
            observations.pop(observation_key, None)
            return None
        # Reconnect the command transport without closing a page that holds a live draft.
        preserve_draft = pre_send and state.get("hasDraft") and state["complete"] and not state["active"]
        if not (state["safe"] or preserve_draft):
            observations.pop(observation_key, None)
            return None
        native_question = "用户:" + state["turn"] if state["turn"] else None
        associated = set(known_turns.get(native_question, []))
        returns = known_returns.get(native_question, [])
        # An earlier finished answer does not satisfy a different, unsent request.
        # A visible partial answer is preserved unless Gemini explicitly reports failure.
        pending_turn = (native_question and not state["complete"] and
                        (not state["hasAnswer"] or state["refused"]) and
                        (associated or returns or direct_question == native_question or
                         (generating and (state["active"] or state["refused"]))))
        if pending_turn:
            if ((direct_question and direct_question != native_question) or
                    (not associated and not returns and not direct_question and
                     (request.get("recentUnverifiedReturn") or request.get("recentUnverifiedDirect")))):
                observations.pop(observation_key, None)
                return None
            if direct and direct_question == native_question:
                associated.add(direct["Id"])
            keys = ["turn:" + state["turn"]] + ["request:" + key for key in sorted(associated)]
            keys += ["return:" + key for key in returns]
        elif (pre_send or unconfirmed) and not state["active"] and state["complete"]:
            keys = [request_key]
        else:
            observations.pop(observation_key, None)
            return None
        signature = (page["id"], keys, state["hash"], state["refused"])
        previous = observations.get(observation_key)
        now = time.monotonic()
        if previous is None or previous[0] != signature:
            observations[observation_key] = (signature, now)
        markers = gemini_recovery_markers(request, keys)
        count, last_attempt = gemini_recovery_history(markers, limit)
        fallback_limit = request.get("dailyBackupAfterRetries")
        if pre_send and not pending_turn and fallback_limit and count >= fallback_limit:
            return DAILY_FALLBACK_READY
        if not (pending_turn and state["refused"]) and (previous is None or previous[0] != signature or now - previous[1] < interval):
            return None
        if count >= limit:
            return "本轮自动重连已达 " + str(limit) + " 次，等待核对原页"
        if last_attempt is not None and time.time() - last_attempt < interval:
            return None
        if waiting_to_send and direct.get("ReplaceDraftText"):
            check = subprocess.run([request["executable"], "--gemini-direct-replace-draft", direct["Id"]],
                                   capture_output=True, timeout=8, creationflags=subprocess.CREATE_NO_WINDOW)
            if check.returncode or not json.loads(check.stdout.decode("utf-8-sig")).get("Allowed"):
                return None
        if tabs.read(target, GEMINI_RECOVERY_VIEW, exact=True, page_id=page["id"], allow_slash=True)[1] != state:
            return None
        number = count + 1
        if expired_direct_receipt_only(request) or not record_gemini_recovery(markers, number):
            return None
        if preserve_draft:
            reader.close()
            result = "已关闭旧控制连接，保留原页草稿，等待重连核对"
        else:
            result = reopen_faulted_gemini_tab(reader, profile, target, page, state, tabs, request["trackingDirectory"])
        return result + "（第 " + str(number) + "/" + str(limit) + " 次）"
    except (TabNotObservable, OSError, ValueError, RuntimeError, subprocess.SubprocessError):
        return "Gemini 自动重连未完成，等待核对原页"


def gemini_action(reader, request, renew_preflight=None):
    try:
        try:
            reply, status = gemini_action_once(reader, request)
        except GeminiSendPreflightError:
            # Both stages are read-only and precede draft edits and send claims.
            # A new transport gets the current ticket and checks the original again.
            retry = renew_preflight(reader) if renew_preflight else None
            if retry is None:
                raise
            reader, request = retry
            reply, status = gemini_action_once(reader, request)
    except GeminiSendPreflightError as exc:
        reason = browser_action_status(exc.cause)
        reply, status = None, (reason or UNCONFIRMED_BROWSER_ACTION) + " · " + exc.stage
    except RuntimeError as exc:
        status = browser_action_status(exc)
        if status is None:
            raise
        reply = None
    except TimeoutError as exc:
        reply, status = None, browser_action_status(exc)
    if reply is None and status and status.startswith((UNCONFIRMED_BROWSER_ACTION, "网页操作超时")):
        profile = getattr(reader, "profile", None)
        if profile and getattr(reader, "debug_endpoint", None) and not is_default_chrome(profile):
            try:
                target = request["target"]
                observer = GeminiSidecarReader(profile, allow_window_fallback=False)
                reply = snapshot(observer, "Gemini", target)
                direct = request.get("direct")
                if direct and (direct.get("Anchor") or direct.get("QuestionId")):
                    BoundGeminiCommand(reader).direct(request, reply)
            except (TabNotObservable, BrowserActionError, TimeoutError):
                pass
    if status and "文件选择器占用" in status and request.get("preferDaily"):
        return reply, status  # Clear the verified same-ticket chooser before considering a reconnect.
    recovery = automatically_reconnect_gemini(reader, request, reply, status)
    return reply, recovery or status


def gemini_action_once(reader, request):
    import traceback
    # A pre-upgrade worker can still own the tab lease and call this hot-loaded handler.
    # Let the new broker validate the same work item and use the new connection mode.
    if not hasattr(reader, "debug_endpoint") and sys.argv[1:2] == ["--gemini-session"]:
        config, profile, exe = sys.argv[2:]
        if os.path.normcase(exe) != os.path.normcase(request["executable"]):
            raise ConfigurationError("Gemini session executable changed")
        return persistent_gemini(config, profile, request)
    profile = getattr(reader, "profile", None) or sys.argv[3]
    # This gate also protects persistent brokers started before this upgrade.
    if is_default_chrome(profile) and not getattr(reader, "debug_endpoint", None) and not request.get("applyModel"):
        if getattr(reader, "awaiting_extension", True):
            finish = getattr(reader, "extension_result", None)
            if finish is None or finish(0) is None:
                pending = getattr(reader, "extension_attach_id", None) is not None
                return None, MEMBER_APPROVAL_PENDING if pending else MEMBER_CONNECTION_REQUIRED
    channel = BoundGeminiCommand(reader)
    target = request["target"]
    direct = request.get("direct")
    if request.get("applyModel"):
        try:
            if not channel.select(target):
                raise ModelUnavailable("请在日常 Chrome 的工作台 Gemini 分组打开唯一的绑定原对话")
            state = channel.evaluate(target, GEMINI_FORM + "return streaming ? 'DWD_BUSY' : 'DWD_READY';")
            if '"DWD_READY"' not in state.split("### Ran", 1)[0]:
                raise ModelUnavailable("Gemini 正在生成，等待原对话空闲后再应用模型")
            channel.apply_model(target, request["selection"])
            status = "已确认模型"
        except ModelUnavailable as exc:
            # The hot-loaded handler has its own exception class. Return an outcome
            # so the broker keeps the approved Chrome connection across page errors.
            status = str(exc)
        return {"Thread": target, "State": status, "Messages": []}, status
    if not hasattr(reader, "gemini_view_cursors"):
        reader.gemini_view_cursors = {}
    observer = GeminiSidecarReader(profile, reader.gemini_view_cursors)
    expired_receipt = expired_direct_receipt_only(request)
    receipt_only = direct is not None and (direct["Anchor"] is not None or direct.get("QuestionId") or expired_receipt)
    writing = not receipt_only and bool(direct or request.get("pending"))
    pages = []
    count = 0
    if getattr(reader, "debug_endpoint", None):
        host = urlsplit(reader.debug_endpoint).netloc
        pages = local_debug_json(host, "/json/list")
        matches = [p for p in pages if p.get("type") == "page" and p.get("url") in (target, target + "/")]
        if len(matches) > 1 and not expired_receipt:
            try:
                consolidate_restored_tabs(profile, target, matches)
            except TabNotObservable:
                pass  # A restored page may still be loading or may have just closed.
            pages = local_debug_json(host, "/json/list")
        count = sum(page.get("type") == "page" and page.get("url") in (target, target + "/") for page in pages)
        if not hasattr(reader, "missing_since"):
            reader.missing_since = {}
        if count:
            reader.missing_since.pop(target, None)
        else:
            reader.missing_since.setdefault(target, time.monotonic())
    if is_default_chrome(profile) and not getattr(reader, "debug_endpoint", None):
        if not channel.select(target):
            return {"Thread": target, "State": "等待日常 Chrome 工作台 Gemini 分组中的绑定原对话", "Messages": []}, None
        if not writing:
            observed = snapshot(channel, "Gemini", target)
            if receipt_only:
                observed["ReceiptHistorySafe"] = False
            status = channel.direct(request, observed) if receipt_only else "已接入日常 Chrome 绑定原页"
            return observed, status
    elif not writing or count > 1:
        try:
            source = GeminiSidecarReader(profile, allow_window_fallback=False) if receipt_only and count == 1 else observer
            reply = snapshot(source, "Gemini", target)
        except TabNotObservable as exc:
            state = str(exc) or "等待后台读取绑定的 Gemini 原对话"
            return {"Thread": target, "State": state, "Messages": []}, state
        if writing:
            return reply, "正在监听绑定对话；多个原页时等待确认投递标签"
        if receipt_only and count != 1:
            reply["ReceiptHistorySafe"] = False
        status = channel.direct(request, reply) if receipt_only else (
            "有用户消息待投递，Codex 回传排队" if request.get("deferSidecar") else
            "已接入绑定原页" if reply["State"] in ("已同步", "生成中") else reply["State"])
        return reply, status
    if getattr(reader, "debug_endpoint", None):
        if count == 0:
            if not direct:
                return None, "未打开绑定的 Gemini 原页"
            if time.monotonic() - reader.missing_since[target] < 20:
                return None, "等待 Chrome 完成会话还原，再核对绑定原页"
            try:
                opened = shared_gemini_page(profile, target, reader.debug_endpoint, request["trackingDirectory"])
            except (ModelUnavailable, TabNotObservable, RuntimeError, OSError, ValueError):
                return None, "原页打开状态待核对"
            if opened is None:
                return None, "已请求打开绑定原页，等待载入或登录"
            return None, "等待命令行识别唯一绑定原页"
        # Waiting for the editor or for generation to finish is still a background poll.
        pending = request.get("pending")
        resume_text = pending["Text"].strip() if pending and not pending.get("Files") else None
        upload_key = ("direct:" + direct["Id"] if direct else "reply:" + pending["BatchId"] if pending else None)
        script = ("() => {if([...document.querySelectorAll('.drive-viewer[role=dialog]')].some(" +
                  "n=>n.getClientRects().length)) return 'viewer';" +
                  GEMINI_FORM + GEMINI_DRAFT_MATCH + GEMINI_OWNED_DRAFT +
                  "const resumeText=" + json.dumps(resume_text) + ", uploadKey=" + json.dumps(upload_key) + ";" +
                  "if(canResumeUpload(uploadKey) || canReleaseOwned()) return 'owned';" +
                  "return streaming ? 'generating' : !editor ? 'loading' : chips.length ? 'files' : "
                  "editor.innerText.trim() && (resumeText===null || !draftMatches(editor,resumeText)) ? 'draft' : 'ready';}")
        try:
            _, composer = ExistingConversationTab(profile).read(target, script, exact=True, allow_slash=True)
        except TabNotObservable:
            composer = None
        replace_pending_draft = composer in ("draft", "files") and bool(pending or
            (direct and direct.get("ReplaceDraftText") is True))
        if composer not in ("ready", "owned") and not replace_pending_draft:
            return None, {"generating": "Gemini 正在生成上一条回复", "draft": "原页有未发送草稿",
                          "files": "原页有待发送附件", "viewer": "Gemini 原页查看器已打开"}.get(composer, "等待原页输入框就绪")
        try:
            observed = snapshot(GeminiSidecarReader(profile), "Gemini", target)
        except TabNotObservable:
            return None, "等待后台读取绑定的 Gemini 原对话"
        if observed["State"] != "已同步" or not observed["Messages"]:
            return observed, "等待原页空闲"
    dedicated_send = writing and bool(getattr(reader, "debug_endpoint", None)) and not is_default_chrome(profile)
    stage = "检查绑定标签"
    try:
        if not channel.select(target):
            if dedicated_send:
                raise BrowserActionError(UNCONFIRMED_BROWSER_ACTION + " · 连接内未识别唯一绑定原页")
            if getattr(reader, "debug_endpoint", None):
                return None, "等待命令行识别唯一绑定原页"
            return None, "等待将绑定原标签移入绿色 DailyWorkDesk Gemini · 原页 组"
        stage = "读取发送前历史"
        reply = snapshot(channel, "Gemini", target)
    except (RuntimeError, TimeoutError) as exc:
        if dedicated_send and browser_action_status(exc):
            raise GeminiSendPreflightError(stage, exc) from exc
        raise
    try:
        history_wait = daily_history_gate(request, reply)
        if history_wait:
            return reply, history_wait
        key = daily_recovery_item(request)
        if key and request.get("preferDaily"):
            checkpoint = daily_history_checkpoint(request, key)
            closed = checkpoint.with_suffix(".closed")
            old_epoch = closed.read_text(encoding="utf-8") if closed.is_file() else None
            new_epoch = reply.get("PageEpoch")
            channel.daily_upload_after_recovery = bool(checkpoint.is_file() and old_epoch and new_epoch and
                float(old_epoch) != float(new_epoch))
        if request.get("dailyFallbackAnchor") and daily_fallback_anchor(reply) != request["dailyFallbackAnchor"]:
            return reply, "日常 Chrome 原页在发送前出现变化，保留消息待核对"
        if request.get("direct"):
            return reply, channel.direct(request, reply)
        if request.get("pending") and reply["State"] == "已同步" and reply["Messages"]:
            return reply, channel.deliver(request, reply)
        return reply, "已接入绑定原页"
    except ModelUnavailable as exc:
        return reply, str(exc)
    except AttachmentUploadError as exc:
        return reply, "附件上传失败，未点击发送 · " + str(exc)
    except (RuntimeError, KeyError, TypeError, ValueError, OSError, subprocess.SubprocessError) as exc:
        frames = [f for f in traceback.extract_tb(exc.__traceback__) if Path(f.filename).name.startswith("ConversationWebReader")]
        point = " / ".join(f.name + " " + str(f.lineno) for f in frames[-3:])
        browser_status = browser_action_status(exc)
        if browser_status:
            return reply, browser_status + " · " + point
        status = "原页操作待核对 · " + type(exc).__name__ + " · " + point
        try:
            result = channel.evaluate(target, """const fields=[...document.querySelectorAll('[contenteditable]')].filter(n=>n.isContentEditable&&n.getClientRects().length);
                return 'DWD_FIELDS_'+fields.length+'_'+fields.slice(0,3).map(n=>[n.tagName,n.parentElement.tagName,n.getAttribute('role')==='textbox'?'textbox':'other'].join('-')).join('_')+'_END';""")
            shape = re.search(r'"DWD_FIELDS_([0-9A-Za-z_-]+?)_END"', result)
            if shape:
                status += " · 编辑区 " + shape.group(1)
        except RuntimeError:
            pass
        return reply, status


def daily_fallback_anchor(page):
    if page.get("State") != "已同步" or not page.get("ReceiptHistorySafe") or page.get("ObservationOnly"):
        return None
    messages = page.get("Messages") or []
    if not messages or messages[-1].get("Author") != "Gemini":
        return None
    latest_user = next((m for m in reversed(messages) if m.get("Author") == "用户"), None)
    if latest_user is None or messages[-1].get("QuestionId") != latest_user["Id"]:
        return None
    return (latest_user["Id"], latest_user.get("Text"), tuple(latest_user.get("AttachmentNames") or ()),
            latest_user.get("ImageCount", 0), messages[-1]["Id"], messages[-1].get("Text"))


def remember_primary_anchor(cache, work_key, page, status=None):
    if status and status.startswith(("已点击发送", "Gemini 正在生成", "原页操作待核对")):
        cache.pop(work_key, None)
    elif page is not None:
        anchor = daily_fallback_anchor(page)
        if anchor:
            cache[work_key] = anchor
        else:
            cache.pop(work_key, None)


def fallback_send_request(request):
    if expired_direct_receipt_only(request):
        return None
    direct = request.get("direct")
    if direct and not (direct.get("Anchor") or direct.get("QuestionId")):
        return dict(request, autoReconnect=False)
    if request.get("pending") and not direct and not request.get("deferSidecar"):
        return dict(request, autoReconnect=False)
    return None


def send_via_daily_backup(connection, actions, request, anchor):
    fallback = fallback_send_request(request)
    target = request["target"]
    if fallback is None or anchor is None:
        return None, "日常 Chrome 回退等待核对专用原页及投递领取", None
    if connection is None or connection.process.poll() is not None or connection.awaiting_extension:
        return None, DAILY_FALLBACK_WAIT, None
    channel = actions.BoundGeminiCommand(connection)
    if not channel.select(target):
        return None, "日常 Chrome 后备分组中未找到唯一的绑定原对话", None
    daily = actions.snapshot(channel, "Gemini", target)
    if daily_fallback_anchor(daily) != anchor:
        return None, "两个 Chrome 的绑定原页尚未对齐，保留消息待核对", None
    direct = fallback.get("direct")
    replacing = bool(fallback.get("pending") or (direct and direct.get("ReplaceDraftText")))
    if not replacing and not channel.draft_state(target):
        payload = fallback.get("direct") or fallback["pending"]
        key = ("direct:" + payload["Id"]) if fallback.get("direct") else ("reply:" + payload["BatchId"])
        if not channel.has_pending_upload(target, key):
            return None, "日常 Chrome 原页正在生成或有其他草稿，保留消息待投递", None
    fallback["dailyFallbackAnchor"] = anchor
    result, status = actions.gemini_action(connection, fallback)
    if result is not None:
        result["DailyBackup"] = True
    attempted = status and status.startswith(("已点击发送", UNCONFIRMED_BROWSER_ACTION, "网页操作超时", "原页操作待核对"))
    return result, "日常 Chrome 后备 · " + (status or "等待原页回执"), anchor[0] if attempted else None


def read_daily_backup(connection, actions, request, anchor):
    if not anchor or connection is None or connection.process.poll() is not None or connection.awaiting_extension:
        return None, None
    if request.get("applyModel") or fallback_send_request(request) is not None:
        return None, None
    channel = actions.BoundGeminiCommand(connection)
    if not channel.select(request["target"]):
        return None, None
    page = actions.snapshot(channel, "Gemini", request["target"])
    if not page.get("ReceiptHistorySafe") or not any(row["Id"] == anchor for row in page.get("Messages", [])):
        return None, None
    if request.get("direct"):
        # The existing member route can verify a positive receipt. A missing row
        # in this browser does not release an outstanding send claim.
        page = dict(page, ReceiptHistorySafe=False)
        status = channel.direct(request, page)
        if not page.get("DirectQuestion") or (request["direct"].get("QuestionId") and not page.get("DirectAnswer")):
            return None, None
    else:
        latest_user = next((row for row in reversed(page["Messages"]) if row.get("Author") == "用户"), None)
        if latest_user is None or latest_user["Id"] == anchor:
            return None, None
        status = None
    page["DailyBackup"] = True
    return page, status


def release_stalled_daily_picker(connection, request, status):
    ticket = request.get("direct")
    if not ticket or ticket.get("Anchor") or ticket.get("QuestionId") or "文件选择器占用" not in (status or ""):
        return False
    pending = subprocess.run([request["executable"], "--gemini-queue", request["workId"]],
                             capture_output=True, timeout=10, creationflags=subprocess.CREATE_NO_WINDOW)
    if pending.returncode:
        return False
    queue = json.loads(pending.stdout.decode("utf-8-sig"))
    row = next((entry for entry in queue["Messages"] if entry["Id"] == ticket["Id"]), None)
    if (not row or row.get("ClaimAt") or row.get("ReceiptId") or
            (row.get("Progress") or {}).get("Step") != "将本地文件交给网页"):
        return False
    tabs = connection.tool("browser_tabs", {"action": "list"})
    current = re.findall(r"(?m)^- \d+: \(current\)[^\r\n]*\((https://[^\s]+)\)[ \t\r]*$", tabs)
    if len(current) != 1 or not same_gemini_conversation(current[0], request["target"]):
        return False
    try:
        connection.tool("browser_file_upload", {})
    except BrowserActionError:
        return False
    return True


def daily_page_error(connection, actions, exc):
    if connection is None or connection.process.poll() is not None or connection.awaiting_extension:
        return False
    if isinstance(exc, (TimeoutError, actions.BrowserActionError, actions.ModelUnavailable)):
        return True
    # A resident Reader may predate the current hot-loaded action module.
    tool = getattr(type(connection), "tool", None)
    return tool is not None and type(exc) is getattr(tool, "__globals__", {}).get("BrowserActionError")


def use_daily_primary(connection, actions, request, open_original=False):
    target = request["target"]
    pending_consent = (connection is not None and connection.awaiting_extension and
                       connection.extension_attach_id is not None and connection.process.poll() is None)
    if pending_consent:
        connection.extension_result(0)
    if (connection is None or connection.process.poll() is not None or
            (connection.awaiting_extension and not (open_original and
             getattr(connection, "opened_bound_conversations", None) is not None))):
        state = "日常 Chrome 未连接，请在绑定对话设置免重复授权，或在归集设置手动连接"
        return {"Thread": target, "State": state, "Messages": [], "DailyBackup": True}, state
    if open_original:
        channel = actions.BoundGeminiCommand(connection)
        if request.get("verifyDailyOpen"):
            try:
                selected = channel.select(target)
                state = "已恢复日常 Chrome 原对话" if selected else channel.selection_status()
            except (actions.BrowserActionError, TimeoutError):
                state = "还未核对到已重开的原页"
            return {"Thread": target, "State": state, "Messages": [], "DailyBackup": True}, state
        if request.get("reopenAfterClose"):
            managed = getattr(connection, "opened_bound_conversations", None) is not None
            try:
                selected = channel.select(target, open_missing=managed, restore_missing=managed, confirmed_closed=True)
                state = "已恢复日常 Chrome 原对话" if selected else channel.selection_status()
            except (actions.BrowserActionError, TimeoutError):
                # A navigation may have reached Chrome even if the tool's reply timed out.
                state = "原页重开回执未确认，请核对本次标签后再重试"
            return {"Thread": target, "State": state, "Messages": [], "DailyBackup": True}, state
        if not channel.select_explicit(target, repair_external=True):
            state = channel.selection_status()
        else:
            code = "async page=>{" + gemini_location_guard("page.url()", target) + "await page.bringToFront();}"
            connection.tool("browser_run_code_unsafe", {"code": code})
            state = "已显示日常 Chrome 原对话"
        return {"Thread": target, "State": state, "Messages": [], "DailyBackup": True}, state
    try:
        reply, status = actions.gemini_action(connection, request)
        if reply is None and release_stalled_daily_picker(connection, request, status):
            return {"Thread": target, "State": "已释放本轮文件选择器", "Messages": [], "DailyBackup": True}, "日常 Chrome · 已释放本轮文件选择器，等待核对草稿"
    except (RuntimeError, OSError, TimeoutError) as exc:
        if not expired_direct_receipt_only(request) and not isinstance(exc, actions.BrowserActionError):
            raise
        # A failed page action does not end the authenticated extension session.
        status = "请求已过期，等待只读核对原页回执" if expired_direct_receipt_only(request) else str(exc)
        reply = None
    if reply is None:
        reply = {"Thread": target, "State": status or "等待日常 Chrome 原页", "Messages": []}
    reply["DailyBackup"] = True
    return reply, "日常 Chrome · " + status if status else "已接入日常 Chrome 绑定原页"


def recover_absent_daily_browser(request, status, cooldown):
    if status != DAILY_BROWSER_ABSENT or not request.get("preferDaily") or not request.get("autoReconnect"):
        return status, cooldown
    now = time.monotonic()
    if now < cooldown:
        return "等待日常 Chrome 启动并载入绑定原页", cooldown
    # The executable checks the currently applied route, binding and setting before opening Chrome.
    args = [request["executable"], "--recover-absent-daily-chrome", request["workId"], request["target"]]
    try:
        launched = subprocess.run(args, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=8,
                                  creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        state = "已请求启动日常 Chrome，等候核对绑定原页" if launched.returncode == 0 else "日常 Chrome 恢复请求未获确认"
    except (OSError, subprocess.TimeoutExpired):
        state = "日常 Chrome 恢复请求未获确认"
    return state, now + 30


def run_gemini_session(config, profile, executable):
    from collections import deque
    from multiprocessing import AuthenticationError
    from multiprocessing.connection import Listener

    address, key = session_address(config, profile, executable)
    dedicated = not is_default_chrome(profile)
    # Windows' first-pipe-instance flag arbitrates concurrent starts.
    reader = None
    daily_reader = None
    daily_credential_revision = None
    daily_retry_at = 0
    daily_launch_cooldown = 0
    daily_profile = Path(os.environ["LOCALAPPDATA"]) / "Google" / "Chrome" / "User Data"
    daily_credential_path = Path(os.environ["LOCALAPPDATA"]) / "DailyWorkDesk" / "gemini-daily-chrome.dat"
    daily_anchors = {}
    primary_anchors = {}
    offline_since = {}
    daily_due = {}
    actions_path, actions = None, None
    renewed = deque(maxlen=128)

    def authorized_request(work, target, kind, item):
        verified = subprocess.run([executable, "--gemini-sidecar-session", work, target, kind, item],
                                  capture_output=True, timeout=12, creationflags=subprocess.CREATE_NO_WINDOW)
        if verified.returncode:
            raise ValueError("Work no longer authorized")
        request = json.loads(verified.stdout.decode("utf-8-sig"))
        if request["executable"] != executable or request["target"] != target or request["workId"] != work:
            raise ValueError("Bound work changed")
        return request

    def start_reader(endpoint):
        cfg = connector(config, "Gemini")
        if endpoint:
            cfg.setdefault("env", {})["PLAYWRIGHT_MCP_CDP_ENDPOINT"] = endpoint
        factory = actions.Reader if dedicated else Reader
        try:
            connection = factory(cfg, profile, "DailyWorkDesk Gemini · 原页",
                                 protect_member_reconnect=not dedicated and endpoint is None)
        except actions.BrowserNotRunning as exc:
            raise BrowserNotRunning(str(exc)) from exc
        except actions.ConfigurationError as exc:
            raise ConfigurationError(str(exc)) from exc
        connection.debug_endpoint = endpoint
        return connection

    def daily_connection(explicit=False, use_existing_only=False):
        nonlocal daily_reader, daily_credential_revision, daily_retry_at
        try:
            with daily_credential_path.open("rb") as file:
                encrypted = file.read(8193)
        except FileNotFoundError:
            encrypted = None
        if encrypted != daily_credential_revision:
            if daily_reader is not None:
                daily_reader.close()
                daily_reader = None
            daily_credential_revision = encrypted
            daily_retry_at = 0
        if daily_reader is not None and daily_reader.process.poll() is None:
            return daily_reader
        retained_targets = {url for work, url in getattr(daily_reader, "daily_unreadable", {})}
        daily_reader = None
        if use_existing_only:
            return None
        if encrypted is None and not explicit:
            return None
        if len(encrypted or b"") > 8192 or encrypted == b"":
            raise BrowserNotRunning("日常 Chrome 连接令牌无法读取，请重新保存")
        if encrypted is not None and time.monotonic() < daily_retry_at and not explicit:
            raise BrowserNotRunning("日常 Chrome 正在等待重试控制连接")
        try:
            token = actions.read_daily_chrome_credential(encrypted) if encrypted is not None else None
            cfg = actions.daily_chrome_connector(config, token)
            daily_reader = actions.Reader(cfg, str(daily_profile), "DailyWorkDesk Gemini",
                                          protect_member_reconnect=True)
        except (actions.BrowserNotRunning, actions.ConfigurationError) as exc:
            raise BrowserNotRunning(str(exc)) from exc
        except UnicodeError as exc:
            raise BrowserNotRunning("日常 Chrome 连接令牌格式无效，请重新保存") from exc
        daily_reader.debug_endpoint = None
        daily_reader.opened_bound_conversations = retained_targets if token else None
        return daily_reader

    with Listener(address, family="AF_PIPE", authkey=key) as listener:
        while True:
            try:
                client = listener.accept()
            except (AuthenticationError, EOFError, OSError):
                continue
            with client:
                try:
                    if not client.poll(5):
                        continue
                    work, target, kind, item = json.loads(client.recv_bytes(8192))
                    check_target("Gemini", target)
                    request = authorized_request(work, target, kind, item)
                    try:
                        endpoint = profile_debug_endpoint(profile)
                    except (OSError, ValueError):
                        endpoint = None
                    changed_module = actions_path != request["module"]
                    if changed_module:
                        actions = current_gemini_handler(request["module"], executable)
                        actions_path = request["module"]
                    if dedicated and kind == "connect-daily-backup":
                        daily_reader = daily_connection(explicit=True)
                        channel = actions.BoundGeminiCommand(daily_reader)
                        try:
                            selected = channel.select_explicit(target, repair_external=request.get("preferDaily", False))
                            observed = actions.snapshot(channel, "Gemini", target) if selected else None
                        except actions.BrowserNotRunning as exc:
                            raise BrowserNotRunning(str(exc)) from exc
                        except (RuntimeError, TimeoutError) as exc:
                            if actions.daily_page_error(daily_reader, actions, exc):
                                raise BrowserNotRunning("日常 Chrome 已连接，当前绑定原页操作未确认") from exc
                            daily_reader.close()
                            daily_reader = None
                            daily_retry_at = time.monotonic() + 180
                            raise BrowserNotRunning(DAILY_FALLBACK_WAIT) from exc
                        if observed is None:
                            raise BrowserNotRunning(channel.selection_status())
                        if not observed.get("ReceiptHistorySafe") or observed.get("State") not in ("已同步", "生成中"):
                            raise BrowserNotRunning("日常 Chrome 已连接，绑定原页历史仍待核对")
                        client.send_bytes(json.dumps({"reply": {"Thread": target, "State": "已连接日常 Chrome 后备", "Messages": []},
                                                      "status": "已连接日常 Chrome 后备"}).encode())
                        continue
                    work_key = (work, target)
                    if request.get("preferDaily"):
                        receipt_only = actions.expired_direct_receipt_only(request)
                        try:
                            connection = daily_connection(use_existing_only=receipt_only)
                            if (not receipt_only and kind != "open-daily" and connection is not None and
                                    connection.opened_bound_conversations is not None and
                                    (target not in connection.opened_bound_conversations or request.get("autoReconnect"))):
                                channel = actions.BoundGeminiCommand(connection)
                                restore = bool(request.get("autoReconnect"))
                                if not channel.select(target, open_missing=True, restore_missing=restore, repair_external=restore):
                                    raise BrowserNotRunning(channel.selection_status())
                                connection.opened_bound_conversations.add(target)
                            reply, status = actions.use_daily_primary(connection, actions, request, kind == "open-daily")
                        except (BrowserNotRunning, actions.BrowserNotRunning) as exc:
                            status = str(exc)
                            if not receipt_only and kind != "open-daily":
                                status, daily_launch_cooldown = actions.recover_absent_daily_browser(
                                    request, status, daily_launch_cooldown)
                            reply = {"Thread": target, "State": status, "Messages": [], "DailyBackup": True}
                        except (RuntimeError, OSError, TimeoutError) as exc:
                            if actions.daily_page_error(daily_reader, actions, exc):
                                status = "日常 Chrome 已连接，当前绑定原页操作未确认"
                                reply = {"Thread": target, "State": status, "Messages": [], "DailyBackup": True}
                            else:
                                was_connected = daily_reader is not None and not daily_reader.awaiting_extension
                                if daily_reader is not None:
                                    daily_reader.close()
                                    daily_reader = None
                                if daily_credential_revision is not None:
                                    daily_retry_at = time.monotonic() + (8 if was_connected else 180)
                                    status = ("日常 Chrome 控制连接中断，等待重连" if was_connected else
                                              "日常 Chrome 扩展连接未完成，可在归集设置重试")
                                    reply = {"Thread": target, "State": status, "Messages": [], "DailyBackup": True}
                                else:
                                    reply, status = actions.use_daily_primary(None, actions, request)
                        client.send_bytes(json.dumps({"reply": reply, "status": status}).encode())
                        continue
                    if dedicated and work_key in daily_anchors:
                        try:
                            observed, observed_status = actions.read_daily_backup(daily_connection(use_existing_only=True), actions, request,
                                                                                 daily_anchors[work_key])
                        except (RuntimeError, OSError, TimeoutError):
                            observed = None
                        if observed is not None:
                            client.send_bytes(json.dumps({"reply": observed, "status": observed_status}).encode())
                            continue
                    identity = (work, target, kind, item)
                    if dedicated:
                        now = time.monotonic()
                        daily_due = {key: seen for key, seen in daily_due.items() if now - seen < 15 * 60}
                        offline_since = {key: seen for key, seen in offline_since.items() if now - seen < 15 * 60}
                        if endpoint is None and identity not in daily_due:
                            offline_at = offline_since.setdefault(identity, now)
                            status = actions.recover_offline_dedicated(profile, request, offline_at)
                            if status == actions.DAILY_FALLBACK_READY:
                                daily_due[identity] = now
                            client.send_bytes(json.dumps({"reply": None, "status": status}).encode())
                            continue
                        if endpoint is not None:
                            offline_since.pop(identity, None)
                    if dedicated and identity in daily_due and actions.fallback_send_request(request) is not None:
                        head = subprocess.run([executable, "--gemini-queue", work], capture_output=True,
                                              timeout=8, check=True, creationflags=subprocess.CREATE_NO_WINDOW)
                        if not request.get("autoReconnect") or json.loads(head.stdout.decode("utf-8-sig")).get("NextSendId") != item:
                            daily_due.pop(identity, None)
                            reply, status = None, "投递设置或发送领取已变化，等待核对原页"
                        else:
                            try:
                                if endpoint is not None:
                                    source = actions.GeminiSidecarReader(profile, allow_window_fallback=False,
                                                                        recover_completed_copy=False)
                                    original = actions.snapshot(source, "Gemini", target)
                                    actions.remember_primary_anchor(primary_anchors, work_key, original)
                            except (actions.TabNotObservable, RuntimeError, OSError):
                                primary_anchors.pop(work_key, None)
                            try:
                                reply, status, anchor = actions.send_via_daily_backup(
                                    daily_connection(use_existing_only=True), actions, request, primary_anchors.get(work_key))
                                if anchor:
                                    daily_anchors[work_key] = anchor
                            except (RuntimeError, OSError, TimeoutError) as exc:
                                if daily_reader is not None and not actions.daily_page_error(daily_reader, actions, exc):
                                    daily_reader.close()
                                    daily_reader = None
                                reply, status = None, actions.DAILY_FALLBACK_WAIT
                        client.send_bytes(json.dumps({"reply": reply, "status": status}).encode())
                        continue
                    if reader is not None and (reader.process.poll() is not None or reader.debug_endpoint != endpoint or
                                               (dedicated and changed_module)):
                        reader.close()
                        reader = None
                    if reader is None:
                        if dedicated and endpoint is None:
                            raise BrowserNotRunning("等待工作台恢复专用 Chrome 本机直连")
                        if not dedicated and endpoint is None and not request.get("applyModel"):
                            raise BrowserNotRunning(MEMBER_CONNECTION_REQUIRED)
                        reader = start_reader(endpoint)

                    def renew_preflight(previous):
                        nonlocal reader
                        identity = (work, target, kind, item)
                        if identity in renewed:
                            return None
                        renewed.append(identity)
                        try:
                            head = subprocess.run([executable, "--gemini-queue", work], capture_output=True,
                                                  timeout=8, check=True, creationflags=subprocess.CREATE_NO_WINDOW)
                            if json.loads(head.stdout.decode("utf-8-sig")).get("NextSendId") != item:
                                return None
                            current = authorized_request(work, target, kind, item)
                            current_endpoint = profile_debug_endpoint(profile)
                        except (OSError, ValueError, subprocess.SubprocessError):
                            return None
                        direct = current.get("direct")
                        if (current["module"] != actions_path or not current_endpoint or
                                not (current.get("pending") or
                                     (direct and not (direct["Anchor"] or direct.get("QuestionId"))))):
                            return None
                        previous.close()
                        reader = None
                        reader = start_reader(current_endpoint)
                        # Replacing only the controller leaves the page and its drafts in place.
                        reader.reconnect_observations = getattr(previous, "reconnect_observations", {})
                        return reader, current

                    reply, status = actions.gemini_action(reader, request, renew_preflight if dedicated else None)
                    if dedicated:
                        actions.remember_primary_anchor(primary_anchors, work_key, reply, status)
                        if status == actions.DAILY_FALLBACK_READY:
                            daily_due[identity] = time.monotonic()
                except MemberReconnectRequired:
                    reader.close()
                    reader = None
                    reply, status = None, MEMBER_CONNECTION_REQUIRED
                except (ModelUnavailable, BrowserActionError, BrowserNotRunning, TimeoutError) as exc:
                    reply, status = None, str(exc) or "等待已登录浏览器打开"
                except (RuntimeError, EOFError, OSError, subprocess.SubprocessError):
                    if reader is not None:
                        reader.close()
                        reader = None
                    reply, status = None, "命令行连接中断，下一轮重新连接并核对原页"
                except (ConfigurationError, ValueError, KeyError, TypeError):
                    reply, status = None, "命令行连接或本轮原页操作尚不可核对"
                try:
                    client.send_bytes(json.dumps({"reply": reply, "status": status}).encode())
                except (EOFError, OSError):
                    pass


def serve(config, profile):
    readers = {}
    daily_launch_cooldown = 0
    try:
        for line in sys.stdin:
            request = json.loads(line)
            model, target = request["model"], request["target"]
            key = None
            command_status = None
            try:
                if request.get("closeBoundTabs") is True:
                    selected_profile = (str(Path(os.environ["LOCALAPPDATA"]) / "Google" / "Chrome" / "User Data")
                                        if request.get("preferDaily") else profile)
                    closed = close_bound_tabs(selected_profile, model, target)
                    reply = {"Thread": target, "State": "已关闭绑定网址的旧标签", "Closed": closed, "Messages": []}
                elif request.get("ensureBrowser") is True:
                    endpoint = ensure_dedicated_chrome(profile, background=request.get("background") is True)
                    reply = {"Thread": target, "State": "专用 Chrome 已连接", "BrowserEndpoint": endpoint, "Messages": []}
                elif request.get("openOriginal") is True:
                    open_bound_original(profile, model, target, request["trackingDirectory"],
                                        background=request.get("background") is True,
                                        prepared_endpoint=request.get("preparedEndpoint"))
                    reply = {"Thread": target, "State": "已打开原对话", "Messages": []}
                elif request.get("connectDailyBackup") or request.get("openDaily") or request.get("applyDailyModel"):
                    if request.get("openDaily"):
                        daily_profile = Path(os.environ["LOCALAPPDATA"]) / "Google" / "Chrome" / "User Data"
                        check_browser(str(daily_profile))
                    reply, status = persistent_gemini(config, profile, request)
                    # Existing brokers hot-load actions but retain their connection loop.
                    # Ask that broker to rebind via the current explicit-open handler, then
                    # verify native history via the original connect command before success.
                    if (request.get("connectDailyBackup") and reply is None and
                            status == "请在日常 Chrome 的工作台后备分组打开唯一的绑定原对话"):
                        route = subprocess.run([request["executable"], "--gemini-browser-route", request["workId"]],
                                               capture_output=True, check=True, timeout=12)
                        route = json.loads(route.stdout.decode("utf-8-sig"))
                        if route.get("Mode") == "daily" and route.get("Target") == target:
                            opened, status = persistent_gemini(config, profile, dict(request, openDaily=True))
                            if opened and opened.get("State") == "已显示日常 Chrome 原对话":
                                reply, status = persistent_gemini(config, profile, request)
                    if reply is None:
                        raise ModelUnavailable(status or DAILY_FALLBACK_WAIT)
                elif request.get("applySelection") and is_default_chrome(profile):
                    reply, status = persistent_gemini(config, profile, request)
                    if reply is None:
                        raise ModelUnavailable(status or "日常 Chrome Gemini 模型暂未核对")
                elif request.get("applySelection"):
                    check_target(model, target)
                    cfg = connector(config, model)
                    try:
                        endpoint = profile_debug_endpoint(profile)
                    except (OSError, ValueError):
                        endpoint = None
                    if endpoint is None:
                        raise ModelUnavailable("请打开启用本机调试的专用 Chrome，已保存网页模型设置。")
                    cfg.setdefault("env", {})["PLAYWRIGHT_MCP_CDP_ENDPOINT"] = endpoint
                    key = json.dumps(cfg, sort_keys=True)
                    if key not in readers:
                        readers[key] = Reader(cfg, profile)
                    channel = BoundGeminiCommand(readers[key])
                    if not channel.select(target):
                        raise ModelUnavailable("请在专用 Chrome 打开唯一的 Gemini 绑定原对话。")
                    state = channel.evaluate(target, GEMINI_FORM + "return streaming ? 'DWD_BUSY' : 'DWD_READY';")
                    if '"DWD_READY"' not in state.split("### Ran", 1)[0]:
                        raise ModelUnavailable("Gemini 正在生成，原对话空闲后可应用设置。")
                    channel.apply_model(target, request["applySelection"])
                    reply = {"Thread": target, "State": "已确认模型", "Messages": []}
                elif model == "Gemini" and request.get("observeGemini") is True:
                    observer = GeminiSidecarReader(profile, allow_window_fallback=False, recover_completed_copy=True)
                    try:
                        reply = snapshot(observer, model, target)
                    except TabNotObservable as exc:
                        probe = ExistingConversationTab(profile).probe(model, target)
                        restore = probe["BrowserConnected"] is False or probe["ExactMatches"] == 0
                        reply = {"Thread": target, "State": str(exc) or "等待后台读取绑定的 Gemini 原对话",
                                 "Messages": [], "NeedsGeminiRestore": restore}
                elif request.get("probe") is True:
                    if model == "Gemini" and is_default_chrome(profile):
                        try:
                            observed = DisplayedGeminiConversation(profile).extract(target)
                            reply = {"State": "显示的原对话可读" if observed["recognized"] else "原对话历史尚不可核验",
                                     "ExactMatches": None}
                        except TabNotObservable:
                            reply = {"State": "等待日常 Chrome 窗口显示绑定的 Gemini 原对话", "ExactMatches": None}
                    else:
                        reply = ExistingConversationTab(profile).probe(model, target)
                elif model == "Gemini" and (request.get("sidecar") is True or request.get("direct")):
                    check_target(model, target)
                    try:
                        reply, command_status = persistent_gemini(config, profile, request)
                    except (EOFError, OSError, ValueError, TimeoutError, ConfigurationError):
                        reply, command_status = None, "工作台等待重新连接常驻 Gemini 会话"
                    if reply is None:
                        reply = ({"Thread": target, "State": command_status or "等待日常 Chrome 连接", "Messages": []}
                                 if is_default_chrome(profile) or request.get("preferDaily") else snapshot(GeminiSidecarReader(profile), model, target))
                    if not (request.get("direct") or request.get("pending")) and reply["State"] == DAILY_BROWSER_ABSENT:
                        state, daily_launch_cooldown = recover_absent_daily_browser(request, reply["State"], daily_launch_cooldown)
                        if state != reply["State"]:
                            reply["State"] = command_status = state
                elif model == "Gemini":
                    observer = DisplayedGeminiConversation(profile) if is_default_chrome(profile) else ExistingConversationTab(profile)
                    reply = snapshot(observer, model, target)
                else:
                    cfg = connector(config, model)
                    key = json.dumps(cfg, sort_keys=True)
                    if key not in readers:
                        readers[key] = Reader(cfg, profile)
                    reply = snapshot(readers[key], model, target)
            except ModelUnavailable as exc:
                reply = {"Thread": target, "State": str(exc), "Messages": []}
            except TabNotObservable:
                state = ("等待专用 Chrome 窗口显示绑定的 Gemini 原对话" if request.get("sidecar") is True
                         else "无法观察已打开的 Gemini 原会话")
                reply = {"Thread": target, "State": state, "Messages": []}
            except ConfigurationError:
                reply = {"Thread": target, "State": "未配置已登录浏览器连接", "Messages": []}
            except BrowserNotRunning as exc:
                state = (DAILY_BROWSER_ABSENT if request.get("openDaily") and str(exc) == DAILY_BROWSER_ABSENT
                         else "等待已登录浏览器打开")
                reply = {"Thread": target, "State": state, "Messages": []}
            except (TimeoutError, subprocess.TimeoutExpired):
                reply = {"Thread": target, "State": "浏览器读取超时，等待重试", "Messages": []}
            except ValueError:
                reply = {"Thread": target, "State": "原生会话地址或消息格式未核对", "Messages": []}
            except (KeyError, OSError, RuntimeError):
                reply = {"Thread": target, "State": "等待浏览器重连", "Messages": []}
            if command_status is not None:
                reply["CommandStatus"] = command_status
            print(json.dumps(reply, ensure_ascii=True), flush=True)
            if reply["State"] in ("浏览器读取超时，等待重试", "等待浏览器重连") and key in readers:
                readers.pop(key).close()
    finally:
        for reader in readers.values():
            reader.close()


if __name__ == "__main__":
    if sys.argv[1:2] == ["--gemini-session"]:
        run_gemini_session(*sys.argv[2:])
    else:
        serve(*sys.argv[1:])
