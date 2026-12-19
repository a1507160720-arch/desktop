from urllib.error import HTTPError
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
from collections import defaultdict, deque
from contextlib import contextmanager
from enum import Enum
from hashlib import sha256
from pathlib import Path
from queue import Empty, Queue
from threading import Thread
from urllib.parse import quote, urlsplit
from urllib.request import HTTPRedirectHandler, ProxyHandler, Request, build_opener

try:
    import tomllib
except ImportError:
    import toml as tomllib


def _capture_loaded_module_hash():
    """Immutable launch identity captured before any file can be replaced."""
    try:
        with open(__file__, "rb") as stream:
            return sha256(stream.read()).hexdigest()
    except OSError:
        return None


LOADED_MODULE_HASH = _capture_loaded_module_hash()


GEMINI_ACTIVE = r"""
  function geminiHasStopControl(){
    return [...document.querySelectorAll('button,[role=button]')].some(button=>
      button.getClientRects().length && !button.closest('[hidden],[aria-hidden=true]') &&
      (button.getAttribute('data-test-id')==='stop-button' ||
       /^(?:停止回答|停止生成|停止响应|停止回复|Stop generating|Stop response|Stop)$/i.test(
          button.getAttribute('aria-label') || button.title || '')));
  }
  function geminiIsGenerating(){
    const markers=document.querySelectorAll('pending-request,[data-streaming="true"],[data-is-streaming="true"]');
    return geminiHasStopControl() || [...markers].some(node=>!node.closest('[hidden],[aria-hidden=true]'));
  }
"""

GEMINI_ATTACHMENT_DIAGNOSTICS = r"""
  function imageEvidence(image) {
    const src=image.currentSrc || image.getAttribute('src') || '';
    let scheme='none',host='';
    try { const address=new URL(src,location.href); scheme=address.protocol;host=address.hostname; } catch {}
    return {State:!src?'missing':!image.complete?'pending':image.naturalWidth>0?'loaded':'broken',
      Scheme:scheme,Host:host};
  }
  function attachmentDiagnostics() {
    if(location.hostname!=='gemini.google.com') return null;
    const editors=[...document.querySelectorAll('[contenteditable=true]')];
    const inputs=[...document.querySelectorAll('input[type=file]')];
    const own=window.__dailyWorkDeskOwnedDraft;
    const composer=own?.form;
    const ancestry=node=>{const rows=[];for(let p=node;p && p!==composer && rows.length<7;p=p.parentElement)
      rows.push({Tag:p.tagName,Class:(typeof p.className==='string'?p.className:'').slice(0,180),
        TestId:(p.getAttribute('data-testid')||p.getAttribute('data-test-id')||'').slice(0,120)});return rows;};
    return {Ready:document.readyState,Visibility:document.visibilityState,
      OwnedDraft:own?{Connected:!!composer?.isConnected,EditorConnected:!!own.editor?.isConnected,
        Registered:!!own.registeredSingleImage,Clicked:!!own.clicked,Released:!!own.released,
        UnownedFileSelection:!!own.unownedFileSelection,SelectedCount:own.selectedFiles?.length??null,
        Handoff:!!own.verifiedFileHandoff,HandoffInputConnected:!!own.verifiedFileHandoff?.input?.isConnected,
        HandoffAgeMs:own.verifiedFileHandoff?Math.round(performance.now()-own.verifiedFileHandoff.at):null,
        Images:[...(composer?.querySelectorAll('img')||[])].slice(-8).map(e=>({...imageEvidence(e),
          Visible:!!e.getClientRects().length,HiddenAncestor:!!e.closest('[hidden],[aria-hidden=true]'),
          Width:e.naturalWidth,Height:e.naturalHeight,Ancestry:ancestry(e)})),
        ProgressCount:composer?.querySelectorAll('[role=progressbar],[aria-busy=true],[data-upload-state=uploading]').length||0}:null,
      PendingImages:[...document.querySelectorAll('img')].filter(e=>!e.closest('user-query,model-response'))
        .slice(-12).map(e=>({...imageEvidence(e),Visible:!!e.getClientRects().length,
          InOwnedComposer:!!composer?.contains(e),Ancestry:ancestry(e)})),
      RecentTransfers:performance.getEntriesByType('resource').filter(e=>e.startTime>=(own?.verifiedFileHandoff?.at??performance.now()-60000))
        .slice(-24).map(e=>{let host='';try{host=new URL(e.name).hostname;}catch{}
          return {Host:host,Type:e.initiatorType,Status:e.responseStatus??null,Duration:Math.round(e.duration)};}),
      Editors:editors.slice(-8).map(e=>({Visible:!!e.getClientRects().length,TextLength:e.textContent.length})),
      FileInputs:inputs.slice(-12).map(e=>({Connected:e.isConnected,Disabled:e.disabled,
        Files:e.files.length,Multiple:e.multiple,Directory:e.webkitdirectory,
        Accept:e.accept.slice(0,300),InForm:!!e.closest('form')})),
      UploadControls:[...document.querySelectorAll('button,[role=button]')]
        .filter(e=>/^(?:上传和工具|Upload and tools|Add files(?: and tools)?|上传文件|Upload files?|添加文件)$/i
          .test((e.getAttribute('aria-label')||e.title||e.innerText||'').trim()))
        .slice(-8).map(e=>({Label:(e.getAttribute('aria-label')||e.title||e.innerText||'').trim(),
          Expanded:e.getAttribute('aria-expanded'),Visible:!!e.getClientRects().length,
          InComposer:!!e.closest('input-area-v2,input-area,form,.input-area-container,.input-area,chat-input')})),
      HistoryImages:[...document.querySelectorAll('user-query img')].slice(-12).map(imageEvidence),
      DialogCount:[...document.querySelectorAll('[role=dialog],[aria-modal=true]')]
        .filter(e=>e.getClientRects().length).length};
  }
"""


EXTRACT = r"""(nativeTurns = false) => {
""" + GEMINI_ACTIVE + GEMINI_ATTACHMENT_DIAGNOSTICS + r"""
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
  let deepseekPageRows=false;
  let deepseekRowsIssue=null;
  let deepseekStableHistory=null;
  let deepseekHistoryHighWater=null;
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
  let historyTailOrdinal=-1;
  const partialGeminiReplies={};
  let generation=null;
  if(location.hostname==='gemini.google.com'){
    const running = 'pending-request,[aria-busy=true],[data-is-streaming=true],[data-streaming=true]';
    const stopped = geminiHasStopControl();
    const visible = n => n.getClientRects().length && !n.closest('[hidden],[aria-hidden=true]') &&
      !['hidden','collapse'].includes(getComputedStyle(n).visibility);
    const groups = [...document.querySelectorAll('.conversation-container')].filter(visible);
    for (const [index, group] of groups.entries()) {
      const turns = [...group.querySelectorAll('user-query,model-response,dual-model-response')].filter(n =>
        n.closest('.conversation-container') === group && visible(n));
      if (turns.length || group.querySelector('pending-request')) historyTailOrdinal=index;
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
        row.ImageEvidence = [...query.querySelectorAll('user-query-file-preview button.preview-image-button img.preview-image')]
          .map(imageEvidence);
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
      // Only native reply controls provide generated artifacts; ordinary Markdown links are not files.
      const artifacts = [];
      if (nativeTurns && nativeReply) {
        const imageSelector='generated-image img,generated-image-viewer img,img[data-generated-image],img[alt]';
        const brandedImage=img=>img.matches('generated-image img,generated-image-viewer img,img[data-generated-image]') ||
            /(?:AI\s*生成|\bAI[ -]generated\b)/i.test(img.getAttribute('alt')||'');
        const generatedImages = [...body.querySelectorAll(imageSelector)].filter(img=>visible(img) && brandedImage(img));
        const knownImageHost = host => /^(?:lh[0-9]+|blogger|ai)\.googleusercontent\.com$/i.test(host);
        const seenImages = new Set();
        for (const [index, img] of generatedImages.entries()) {
          const src = img.currentSrc || img.getAttribute('src');
          let locator = null;
          if (src) {
            try {
              const u = new URL(src, location.href);
              if ((u.protocol === 'https:' && !u.username && !u.password && !u.port &&
                  (u.hostname === location.hostname || knownImageHost(u.hostname))) ||
                  (u.protocol === 'blob:' && u.origin === location.origin))
                locator = u.href;
            } catch {}
          }
          if (locator && seenImages.has(locator)) continue;
          if(locator) seenImages.add(locator);
          artifacts.push({ Kind:'image', Name:'Gemini 生成图片', Url:locator, ImageIndex:index,
              Loaded:img.complete && img.naturalWidth > 0 });
        }
        const knownDownloadHost = host => host === location.hostname || host === 'drive.usercontent.google.com' || knownImageHost(host);
        const acceptedLocator = (raw, approveHost) => {
          if (!raw) return null;
          try {
            const u = new URL(raw, location.href);
            return (u.protocol === 'https:' && !u.username && !u.password && !u.port && !u.hash && approveHost(u.hostname)) ||
              (u.protocol === 'blob:' && u.origin === location.origin) ? u.href : null;
          } catch { return null; }
        };
        for (const a of reply.querySelectorAll('a[download]')) {
          if (!visible(a) || !a.getAttribute('href')) continue;
          const url=acceptedLocator(a.href, knownDownloadHost);
          if (url && artifacts.some(item=>item.Url===url)) continue;
          artifacts.push({Kind:'document', Name:a.download || a.getAttribute('data-file-name') || 'Gemini 生成文件', Url:url});
        }
        if (!artifacts.some(item => item.Kind === 'document') &&
          [...reply.querySelectorAll('canvas-card,artifact-card,code-artifact,button[aria-label],button[mattooltip]')].some(node =>
            visible(node) && (node.matches('canvas-card,artifact-card,code-artifact') ||
              /^(?:Download (?:file|document)|Export to (?:Docs|Sheets)|下载(?:文件|文档)|导出到(?:文档|表格))$/i.test(
                (node.getAttribute('aria-label') || node.getAttribute('mattooltip') || '').trim()))))
          artifacts.push({Kind:'document', Name:'Gemini 生成文件', Url:null});
      }
      append(body, 'Gemini');
      if (output.length === before + 1 && artifacts.length) {
        output.push({Author:'Gemini', Text:'Gemini 生成了附件', Markdown:null});
      }
      if (output.length === before + 2) {
        const answer = output[output.length-1];
        answer.Id = reply.getAttribute('data-response-id') || answer.Id;
        if (nativeTurns) {
          if (!nativeReply) throw Error("Missing native reply ID");
          answer.Id = nativeReply;
        }
        answer.PromptIndex = before;
        if (artifacts.length) answer.NativeGeneratedArtifacts = artifacts.slice(0, 8);
      }
    }
  } else if(location.hostname==='chat.deepseek.com'){
    function appendDeepSeekReply(wrapper, body, assistant){
      const before = output.length;
      append(body, 'DeepSeek');
      if (output.length === before + 1) {
        const parent = assistant?.closest('[data-parent-message-id]') || wrapper.closest('[data-parent-message-id]');
        const parentId = parent && parent.getAttribute('data-parent-message-id');
        if (parentId) output[before].NativeParentId = parentId;
      }
    }
    const deepSeekFiles='[data-file-name],[data-testid="attachment-name"],[data-testid="file-name"]';
    const deepSeekNativeAttachments='.cc804671 img._9f130b7[alt],._25c7358 .e70accd6';
    const deepSeekFileNames = (root,native=true) => {
      const selector=native?deepSeekFiles+','+deepSeekNativeAttachments:deepSeekFiles;
      const nodes=[...root.querySelectorAll(selector)].filter(n=>!n.closest('[hidden],[aria-hidden="true"]') &&
        !n.parentElement?.closest(selector));
      return nodes.map(n=>(n.getAttribute('data-file-name')||(native&&n.getAttribute('alt'))||n.textContent||'').trim()).filter(Boolean);
    };
    const deepSeekPrompt = (root,native=true) => {
      const cloned=root.cloneNode(true);
      cloned.querySelectorAll('[data-testid="attachment"],[data-testid="attachment-chip"],[data-testid="attachment-preview"],'+
        (native?'.cc804671,._25c7358,':'')+deepSeekFiles).forEach(n=>n.remove());
      return clean(cloned);
    };
    const recordLegacyReceipt = (row,wrapper,body,names,text) => {
      const oldNames=deepSeekFileNames(wrapper,false);
      const oldText=oldNames.length?(deepSeekPrompt(body,false)||'附件：'+oldNames.join('、')):clean(body);
      if(oldText && (oldText!==text||JSON.stringify(oldNames)!==JSON.stringify(names)))
        row.LegacyReceipt={Text:oldText,AttachmentNames:oldNames};
    };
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
      if(own){
        const names=deepSeekFileNames(n), text=names.length?deepSeekPrompt(own):clean(own);
        const before=output.length;
        append(own,'用户',text || (names.length?'附件：'+names.join('、'):''));
        if(output.length>before && names.length){
          output[before].AttachmentNames=names;output[before].ReceiptBody=text;
          recordLegacyReceipt(output[before],n,own,names,text);
        }
        recognized=true; continue;
      }
      const markdown=n.matches('.ds-markdown')?n:n.querySelector('.ds-markdown');
      if(assistant || markdown) {
        appendDeepSeekReply(n, (assistant && (assistant.querySelector('.ds-markdown') || assistant)) || markdown, assistant);
        recognized=true;
        continue;
      }
      const actions=[...n.querySelectorAll('button,[role=button]')];
      if(actions.some(b=>/^(?:编辑|编辑消息|Edit|Edit message)$/i.test(b.getAttribute('aria-label')||b.getAttribute('title')||''))){
        append(n,'用户');
        recognized=true;
      }
    }
    // Provider adapter: normalize the virtualized DeepSeek history without reading through hidden copies.
    function deepseekStableSegments(rows) {
      const pairs=[];
      let question=null;
      for(const row of rows){
        if(!row){question=null;continue;}
        if(row.Author==='用户'){question=row;continue;}
        if(row.Author==='DeepSeek' && question){
          pairs.push([question,row]); question=null;
        } else question=null;
      }
      return pairs;
    }
    function deepseekVirtualHistory(){
      const visible=n=>n.getClientRects().length && !n.closest('[hidden],[aria-hidden="true"]') &&
        !['hidden','collapse'].includes(getComputedStyle(n).visibility);
      const rowKey='data-virtual-list-item-key';
      const lists=[...document.querySelectorAll('.ds-virtual-list-visible-items')].filter(n=>
        visible(n) && [...n.children].some(r=>r.hasAttribute(rowKey)));
      if(lists.length!==1)return {issue:lists.length?'multiple-history-lists':'no-history-list'};
      const nodes=[...lists[0].children].filter(x=>x.hasAttribute(rowKey));
      if(nodes.length<2)return {issue:'history-not-rendered'};
      const rows=[];
      let prior=0, highWater=0, partial=false, deferred=false, unordered=false;
      const seen=new Set();
      for(let i=0;i<nodes.length;i++){
        const row=nodes[i], key=row.getAttribute(rowKey);
        const optimistic=/^-[1-9][0-9]{0,11}$/.test(key);
        if(seen.has(key) || (!optimistic && !/^[1-9][0-9]{0,11}$/.test(key)))
          return {issue:'invalid-row-key'};
        seen.add(key);
        if(optimistic){
          // Keep the rendered question for a direct receipt only; never use its key as identity.
          deferred=true;
        } else {
          if(Number(key)<=prior) unordered=true;
          prior=Number(key);
          highWater=Math.max(highWater,prior);
        }
        const users=row.querySelectorAll('.ds-message.d29f3d7d,[data-message-author-role="user"],[data-message-role="user"]');
        const models=row.querySelectorAll('.ds-assistant-message-main-content');
        const outer=xs=>[...xs].filter(n=>![...xs].some(x=>x!==n&&x.contains(n)));
        const own=outer(users), model=outer(models);
        if(optimistic && (own.length!==1 || model.length)){rows.push(null);continue;}
        if(own.length+model.length!==1){
          if(i===nodes.length-1 && !own.length && !model.length && !clean(row)){partial=true;break;}
          return {issue:'unknown-row-role'};
        }
        const body=own[0]||model[0], author=own.length?'用户':'DeepSeek';
        const names=own.length?deepSeekFileNames(row):[];
        const receiptBody=own.length?(names.length?deepSeekPrompt(body):clean(body)):null;
        const value=own.length?(receiptBody || (names.length?'附件：'+names.join('、'):'')):clean(body,true);
        if(!value){
          if(i===nodes.length-1 && model.length){partial=true;break;}
          return {issue:'row-text-not-rendered'};
        }
        const item={Id:'DeepSeekPageRow:'+key,Author:author,Text:own.length?value:clean(body),
                   Markdown:own.length?null:value,Optimistic:optimistic,AttachmentNames:names,ReceiptBody:receiptBody};
        if(own.length&&names.length)recordLegacyReceipt(item,row,body,names,receiptBody);
        rows.push(item);
      }
      if(deferred || unordered){
        const tail=rows[rows.length-1], prompt=rows[rows.length-2];
        const candidate=!unordered && !partial && nodes.length===rows.length && prompt?.Optimistic &&
          tail?.Author==='DeepSeek' && !tail.Optimistic ? [prompt,tail] : null;
        return {issue:'invalid-row-key', stablePairs:unordered?[]:deepseekStableSegments(rows.map(r=>r?.Optimistic?null:r)), highWater,
                tailId:tail?.Id||null, candidate, receiptRows:partial?null:rows};
      }
      return rows.some(r=>r.Author==='用户')?{rows,partial,highWater:prior}:{issue:'no-user-rows'};
    }
    const users=output.filter(r=>r.Author==='用户');
    if(!users.length || users.some(r=>!r.Id) || new Set(users.map(r=>r.Id)).size!==users.length){
      const adapted=deepseekVirtualHistory();
      if(adapted.rows){
        output.splice(0,output.length,...adapted.rows);
        recognized=true;
        deepseekPageRows=true;
        deepseekHistoryHighWater=adapted.highWater;
        excludedPartial=excludedPartial||adapted.partial;
      } else {
        deepseekRowsIssue=adapted.issue;
        deepseekStableHistory=adapted.stablePairs?{pairs:adapted.stablePairs,tailId:adapted.tailId,highWater:adapted.highWater,candidate:adapted.candidate,receiptRows:adapted.receiptRows||null}:null;
      }
    }
  }
  const active=location.hostname==='gemini.google.com' ? geminiIsGenerating() :
    !!document.querySelector('pending-request,[data-streaming="true"],[data-is-streaming="true"]') ||
    geminiHasStopControl();
  const result={url, recognized, active: active || (location.hostname==='gemini.google.com' && excludedPartial),
    excludedPartial, partialGeminiReplies, output, deepseekPageRows, deepseekRowsIssue, deepseekStableHistory, deepseekHistoryHighWater, receiptHistorySafe, receiptUnsafeThrough, historyTailOrdinal, generation,
    nativeClicks:nativeTurns && location.hostname==='gemini.google.com' ?
      window.__dailyWorkDeskNativeClicks?.read() || [] : [],
    pageEpoch:String(performance.timeOrigin),attachmentDiagnostics:attachmentDiagnostics()};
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
ATTACHMENT_PREVIEW_WAIT = "等待本轮附件预览"
LEGACY_ATTACHMENT_PREVIEW_WAIT = "工作台已选中文件，等待本轮附件预览"
LEGACY_UNCONFIRMED_BROWSER_ACTION = UNCONFIRMED_BROWSER_ACTION + "，继续复用当前浏览器连接"


class GeminiRecoveryPhase(Enum):
    HISTORY = "原页历史载入"
    RECEIPT = "本轮原生回执"
    RESPONSE = "同轮 Gemini 回复"
    ATTACHMENT = "附件准备和预览"
    PAGE = "原页操作"
    LEASE = "绑定原页操作权"
    GENERATING = "Gemini 回复生成"
    EMPTY_GENERATION = "已核实送达但原页空转"


DAILY_RECOVERY_STATUS = {
    "等待原生会话历史载入或消息识别": GeminiRecoveryPhase.HISTORY,
    "等待后台读取绑定的 Gemini 原对话": GeminiRecoveryPhase.HISTORY,
    "等待核对原页重复消息": GeminiRecoveryPhase.HISTORY,
    "重连后等待核对原页历史与附件": GeminiRecoveryPhase.HISTORY,
    "重连后原页历史尚有未识别的消息，等待核对": GeminiRecoveryPhase.HISTORY,
    "重连后原页有尚未归属的原生编号，等待核对回执": GeminiRecoveryPhase.RECEIPT,
    "已点击发送，等待原对话消息回执": GeminiRecoveryPhase.RECEIPT,
    "等待核对本轮原页消息": GeminiRecoveryPhase.RECEIPT,
    "等待上一轮 Gemini 原生回执": GeminiRecoveryPhase.RECEIPT,
    ATTACHMENT_PREVIEW_WAIT: GeminiRecoveryPhase.ATTACHMENT,
    LEGACY_ATTACHMENT_PREVIEW_WAIT: GeminiRecoveryPhase.ATTACHMENT,
    "附件上传失败，未点击发送": GeminiRecoveryPhase.ATTACHMENT,
    UNCONFIRMED_BROWSER_ACTION: GeminiRecoveryPhase.PAGE,
    LEGACY_UNCONFIRMED_BROWSER_ACTION: GeminiRecoveryPhase.PAGE,
    "网页操作超时": GeminiRecoveryPhase.PAGE,
    "网页操作超时，等待核对原页": GeminiRecoveryPhase.PAGE,
    "原页操作待核对": GeminiRecoveryPhase.PAGE,
    "等待原页空闲": GeminiRecoveryPhase.PAGE,
    "等待原页输入框就绪": GeminiRecoveryPhase.PAGE,
    "等待命令行识别唯一绑定原页": GeminiRecoveryPhase.PAGE,
    "等待绑定原页操作权": GeminiRecoveryPhase.LEASE,
}


# Keep upload evidence scoped to the owned composer, not the chat history.
GEMINI_UPLOAD_HEALTH = r"""
    if(expected.length && form){
        const shown=n=>n.isConnected && n.getClientRects().length && !n.closest('[hidden],[aria-hidden=true]');
        const markers='[data-upload-state],[data-upload-status],[data-upload-progress],[role=progressbar],progress,'+
          'mat-progress-bar,mat-progress-spinner,[aria-busy="true"],[data-testid*="upload-progress"],[data-test-id*="upload-progress"],'+
          '.upload-progress,.uploading,.upload-spinner,[role=alert],[aria-live]';
        const state=n=>[n.getAttribute('data-upload-state'),n.getAttribute('data-upload-status')].filter(Boolean).join(' ');
        const label=n=>[n.getAttribute('aria-label'),n.title,n.getAttribute('data-state'),state(n)].filter(Boolean).join(' ');
        const itemNodes=new Set(chips.flatMap(n=>[n,...n.querySelectorAll('*')]));
        const signals=[...form.querySelectorAll(markers)].filter(shown);
        const ownedArea=[...(new Set([...chips,...signals]))];
        const failed=/上传失败|未能上传|无法上传|文件过大|upload (?:failed|error)|failed to upload|couldn.t upload|file too large/i;
        const explicitFailure=/\b(failed|failure|error|rejected)\b/i;
        if(ownedArea.some(n=>explicitFailure.test(state(n)) ||
            failed.test(label(n)+' '+(n.matches('[role=alert],[aria-live]') ? n.textContent : ''))))
            return 'DWD_UPLOAD_FAILED';
        if(form.getAttribute('aria-busy')==='true' || ownedArea.some(n=>{
            if(/\b(uploading|pending|processing|scanning|preparing|queued)\b/i.test(state(n))) return true;
            if(/^(上传中|正在上传|正在处理附件|uploading|processing (?:file|attachment)|preparing upload)\b/i.test(label(n))) return true;
            if(/上传中|正在上传|正在处理附件|uploading(?: (?:file|attachment))?[.…]*$/i.test(
                (n.matches('[role=alert],[aria-live]') ? n.textContent.trim() : ''))) return true;
            if(n.matches('progress,mat-progress-bar,[role=progressbar],[data-upload-progress]')){
                const value=n.getAttribute('aria-valuenow') ?? n.getAttribute('value') ?? n.getAttribute('data-upload-progress');
                const max=n.getAttribute('aria-valuemax') ?? n.getAttribute('max') ?? '100';
                return value===null || !Number.isFinite(Number(value)) || Number(value)<Number(max);
            }
            return (itemNodes.has(n) || form.contains(n)) &&
                n.matches('mat-progress-spinner,[aria-busy="true"],[data-testid*="upload-progress"],[data-test-id*="upload-progress"],.upload-progress,.uploading,.upload-spinner');
        })) return 'DWD_UPLOAD_BUSY';
        const previews=chips.flatMap(chip=>[...chip.querySelectorAll('img.gem-attachment-style-img,img.preview-image')]).filter(shown);
        if(previews.some(img=>!(img.currentSrc || img.getAttribute('src')) || !img.complete))
            return 'DWD_UPLOAD_BUSY';
        if(previews.some(img=>img.naturalWidth===0)) return 'DWD_UPLOAD_FAILED';
    }
"""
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
    adapter = Path(__file__).with_suffix(".rendering.cjs")
    if adapter.is_file():
        previous_init = env.get("PLAYWRIGHT_MCP_INIT_PAGE") or os.environ.get("PLAYWRIGHT_MCP_INIT_PAGE")
        if previous_init:
            env["DWD_RENDERING_PREVIOUS_INIT_PAGE"] = previous_init
        env["PLAYWRIGHT_MCP_INIT_PAGE"] = str(adapter)
        args = ["--require", str(adapter), *args]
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
    @staticmethod
    def verify_profile(profile):
        check_browser(profile)

    def __init__(self, cfg, profile, session_name=None, protect_member_reconnect=False):
        if (session_name and is_default_chrome(profile) and "--extension" in cfg.get("args", [])
                and sys.argv[1:2] != ["--gemini-session"]):
            raise ConfigurationError("日常 Chrome 的工作台连接由常驻进程独占，请通过 persistent_gemini 复用")
        self.verify_profile(profile)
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

    def call(self, method, params, timeout=12):
        if self.awaiting_extension and method == "tools/call" and params["name"] == "browser_tabs":
            if self.extension_attach_id is None:
                self.extension_attach_id = self.start_call(method, params)
            result = self.extension_result(48)
            if result is None:
                raise BrowserNotRunning(MEMBER_APPROVAL_PENDING)
            return result
        result = self.receive_call(self.start_call(method, params), timeout)
        if result is None:
            raise TimeoutError("Read-only browser call timed out")
        return result

    def tool(self, name, arguments, timeout=12):
        result = self.call("tools/call", {"name": name, "arguments": arguments}, timeout=timeout)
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
    def __init__(self, message="", *, observation_code="binding-unavailable", match_count=None):
        super().__init__(message)
        self.observation_code = observation_code
        self.match_count = match_count


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def local_debug_json(host, path):
    http = build_opener(ProxyHandler({}), NoRedirect())
    with http.open("http://" + host + path, timeout=3) as response:
        return json.loads(response.read(1024 * 1024))


def profile_debug_address(profile):
    with (Path(profile) / "DevToolsActivePort").open(encoding="ascii") as marker:
        port, identity = marker.read(512).splitlines()
    if not re.fullmatch(r"[0-9]{1,5}", port) or not 1 <= int(port) <= 65535 or not re.fullmatch(
            r"/devtools/browser/[a-fA-F0-9-]{36}", identity):
        raise ValueError("Invalid Chrome debug marker")
    host = "127.0.0.1:" + port
    return "ws://" + host + identity


def profile_debug_endpoint(profile):
    endpoint = profile_debug_address(profile)
    if local_debug_json(urlsplit(endpoint).netloc, "/json/version").get("webSocketDebuggerUrl") != endpoint:
        raise ValueError("Chrome debug marker no longer matches the profile")
    return endpoint


_daily_inventory_connections = {}


def chrome_page_inventory(profile, approval_timeout=4, allow_request=False):
    """Read only page identifiers and URLs via the profile's own loopback endpoint."""
    endpoint = profile_debug_address(profile)
    try:
        host = urlsplit(profile_debug_endpoint(profile)).netloc
        pages = local_debug_json(host, "/json/list")
        if not isinstance(pages, list):
            raise ValueError("Invalid Chrome page inventory")
    except HTTPError as exc:
        if exc.code != 404 or not is_default_chrome(profile):
            raise
        # Chrome's user-enabled DevTools endpoint can offer WebSocket only.
        # Use its normal authorization flow; no page attachment or navigation.
        try:
            import websocket
        except ImportError as exc:
            raise OSError("Chrome inventory WebSocket dependency unavailable") from exc
        try:
            key = str(Path(profile).resolve()).casefold()
            previous = _daily_inventory_connections.get(key)
            if previous and previous[0] != endpoint:
                _daily_inventory_connections.pop(key, None)
                previous[1].close(timeout=1)
                previous = None
            if not previous:
                if not allow_request:
                    raise OSError("日常 Chrome 后台核对未授权；不会自动弹窗")
                connection = websocket.create_connection(endpoint, timeout=approval_timeout, suppress_origin=True,
                                                         http_no_proxy=["127.0.0.1"])
                _daily_inventory_connections[key] = (endpoint, connection)
            else:
                connection = previous[1]
            try:
                connection.send(json.dumps({"id": 1, "method": "Target.getTargets"}))
                result = json.loads(connection.recv())
            except (websocket.WebSocketException, OSError, ValueError):
                _daily_inventory_connections.pop(key, None)
                connection.close(timeout=1)
                raise
            if result.get("id") != 1 or "error" in result:
                raise ValueError("Chrome inventory authorization unconfirmed")
            targets = result.get("result", {}).get("targetInfos")
            if not isinstance(targets, list):
                raise ValueError("Invalid Chrome target inventory")
            pages = [{"type": "page", "id": row["targetId"], "url": row["url"]}
                     for row in targets if row.get("type") == "page"
                     and row.get("subtype") not in ("prerender", "portal")]
        except (websocket.WebSocketException, KeyError, TypeError, AttributeError) as exc:
            raise OSError("Chrome inventory connection unconfirmed") from exc
    if profile_debug_address(profile) != endpoint:
        raise ValueError("Chrome profile changed during inventory inspection")
    return pages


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
    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint size, time; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput input);
    public static long InputTick() {
        var input = new LastInput { size = (uint)Marshal.SizeOf(typeof(LastInput)) };
        return GetLastInputInfo(ref input) ? (long)input.time : -1;
    }
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X,Y; }
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h,uint flags);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point p);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags,uint dx,uint dy,uint data,UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd,int nCmdShow);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern void keybd_event(byte bVk,byte bScan,uint dwFlags,UIntPtr extra);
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
$exhaustive=$env:DWD_REPAIR_EXHAUSTIVE -eq '1'
$boundGroup=$env:DWD_REPAIR_GROUP
function MatchesWorkGroup($entry) {
    if (!$boundGroup) { return $true }
    $label=$entry.Tab.Current.Name
    return $label.EndsWith((' - 属于“'+$boundGroup+'”群组'),[StringComparison]::Ordinal) -or
           $label.EndsWith((' - Part of group '+$boundGroup),[StringComparison]::Ordinal)
}
function Property($property,$expected) {
    [Windows.Automation.PropertyCondition]::new($property,$expected)
}
function BrowserWindows {
    foreach ($p in Get-CimInstance Win32_Process -Filter "Name='chrome.exe'") {
        if ($exhaustive -and $p.SessionId -eq [Diagnostics.Process]::GetCurrentProcess().SessionId -and !$p.CommandLine) {
            throw '无法验证一个 Chrome 进程的配置范围，未确认全量标签'
        }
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
function RestoreTab($original,$last,$foreground) {
    if ([RepairInput]::GetForegroundWindow() -ne $foreground) { return }
    try {
        if ($last.Current.IsSelected -and !$original.Current.IsSelected) { $original.Select() }
    } catch [Windows.Automation.ElementNotAvailableException] {}
}
$script:autoForeground=$env:DWD_REPAIR_AUTO_FOREGROUND -eq '1'
$script:restoreForeground=[IntPtr]::Zero
$script:foregroundTarget=[IntPtr]::Zero
function EnsureForeground($window) {
    $hwnd=[IntPtr]$window.Current.NativeWindowHandle
    if ([RepairInput]::GetForegroundWindow() -eq $hwnd) { return $true }
    if (!$script:autoForeground) { return $false }
    $before=[RepairInput]::GetForegroundWindow()
    if ($before -eq [IntPtr]::Zero) { return $false }
    $script:restoreForeground=$before
    $script:foregroundTarget=$hwnd
    [void][RepairInput]::ShowWindow($hwnd,9)
    # Pressing Alt satisfies Windows' foreground lock before SetForegroundWindow.
    [RepairInput]::keybd_event(0x12,0,0,[UIntPtr]::Zero)
    try {
        [void][RepairInput]::SetForegroundWindow($hwnd)
        [void][RepairInput]::BringWindowToTop($hwnd)
    } finally { [RepairInput]::keybd_event(0x12,0,2,[UIntPtr]::Zero) }
    for($i=0;$i -lt 12 -and [RepairInput]::GetForegroundWindow() -ne $hwnd;$i++){ Start-Sleep -Milliseconds 100 }
    if ([RepairInput]::GetForegroundWindow() -ne $hwnd) {
        $script:restoreForeground=[IntPtr]::Zero
        return $false
    }
    return $true
}
function RestoreForegroundAfterInventory {
    if ($script:restoreForeground -eq [IntPtr]::Zero) { return }
    # Never steal focus back if the operator switched windows during the inventory.
    if ([RepairInput]::GetForegroundWindow() -ne $script:foregroundTarget) { return }
    [void][RepairInput]::SetForegroundWindow($script:restoreForeground)
    $script:restoreForeground=[IntPtr]::Zero
}
function IsTarget([string]$address) {
    if (!$address) { return $false }
    if ($address -notmatch '^[a-z]+://') { $address='https://'+$address }
    [uri]$url=$null
    [uri]::TryCreate($address,[UriKind]::Absolute,[ref]$url) -and $url.Scheme -eq 'https' -and
        !$url.UserInfo -and !$url.Fragment -and
        $url.GetLeftPart([UriPartial]::Path).TrimEnd('/') -ceq $target
}
function CheckIdle($window) {
    $docs=$window.FindAll($scope::Descendants,(Property $e::ControlTypeProperty $types::Document))
    # A minimized Chrome window may expose only its tab strip.
    if ($boundGroup -and !$docs.Count) {
        $handle=[IntPtr]$window.Current.NativeWindowHandle
        $state=$window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Current.WindowVisualState
        if ($state -eq [Windows.Automation.WindowVisualState]::Minimized) {
            $script:minimizedForCheck=$handle
            $script:previousFocus=[RepairInput]::GetForegroundWindow()
            [void][RepairInput]::ShowWindow($handle,4)
        }
        for($i=0;$i -lt 8 -and !$docs.Count;$i++) {
            Start-Sleep -Milliseconds 175
            $docs=$window.FindAll($scope::Descendants,(Property $e::ControlTypeProperty $types::Document))
        }
    }
    $page=@($docs | Where-Object {
        $pattern=$null
        $_.TryGetCurrentPattern($value,[ref]$pattern) -and (IsTarget $pattern.Current.Value)
    })
    if ($page.Count -ne 1) { throw '绑定原页暂不能核对草稿及生成状态' }
    $nodes=$page[0].FindAll($scope::Descendants,[Windows.Automation.OrCondition]::new(
        (Property $e::ControlTypeProperty $types::Edit),(Property $e::ControlTypeProperty $types::Button),
        (Property $e::ControlTypeProperty $types::ProgressBar)))
    foreach ($node in $nodes) {
        if ($node.Current.ControlType -eq $types::ProgressBar -and !$node.Current.IsOffscreen) {
            throw '绑定原页仍有任务执行，稍后核对'
        }
        $name=$node.Current.Name
        if ($name -match '^(停止回答|停止生成|停止响应|停止回复|停止输出|Stop generating|Stop response|Stop|(?:移除|删除|取消上传)(?:此|该)?(?:文件|图片|图像|附件|预览)|(?:Remove|Delete|Cancel upload)(?: this)? (?:file|image|attachment|preview)|正在上传|Uploading)(?:$|\s|[：:，,])') {
            throw '绑定原页仍在生成或有待发送附件，稍后核对'
        }
    }
    $editors=@($nodes | Where-Object { $_.Current.ControlType -eq $types::Edit -and
        $_.Current.Name -match '^(为 Gemini 输入提示|Enter a prompt for Gemini)$' })
    if ($editors.Count -ne 1) { throw '绑定原页编辑区暂不能核对' }
    if ($boundGroup -and $env:DWD_REPAIR_STALE_TEXT -eq '1' -and !$editors[0].Current.HasKeyboardFocus) { return }
    $text=$null
    if ($editors[0].TryGetCurrentPattern($value,[ref]$text)) { $draft=$text.Current.Value }
    elseif ($editors[0].TryGetCurrentPattern([Windows.Automation.TextPattern]::Pattern,[ref]$text)) {
        $draft=$text.DocumentRange.GetText(-1)
    } else { throw '绑定原页草稿暂不能读取' }
    $draft=("$draft").Trim()
    if ($boundGroup -and $draft -match '^(问问 Gemini|Ask Gemini|为 Gemini 输入提示|Enter a prompt for Gemini)$') {
        $ready=@($nodes | Where-Object { $_.Current.ControlType -eq $types::Button -and $_.Current.IsEnabled -and
            $_.Current.Name -match '^(发送|发送消息|提交|Send|Send message|Submit)$' })
        if (!$ready.Count) { return }
    }
    if ($draft) { throw '绑定原页有未发送草稿，稍后核对' }
}
function CloseGroup($window,$group) {
    $hwnd=[IntPtr]$window.Current.NativeWindowHandle
    if ([RepairInput]::GetForegroundWindow() -ne $hwnd) {
        throw '需前台化：请将绑定原页所在的日常 Chrome 窗口置于前台后再关闭标签组'
    }
    $rect=$group.Current.BoundingRectangle
    if ($rect.IsEmpty -or $rect.Width -le 0 -or !(IsTarget (CurrentAddress $window))) {
        throw '标签组位置发生变化，保留原页'
    }
    $point=[RepairInput+Point]::new()
    $point.X=[int]($rect.Left+$rect.Width/2);$point.Y=[int]($rect.Top+$rect.Height/2)
    if ([RepairInput]::GetAncestor([RepairInput]::WindowFromPoint($point),2) -ne $hwnd) {
        throw '需前台化：绑定原页的标签组被其他窗口遮挡'
    }
    $before=[RepairInput+Point]::new()
    [void][RepairInput]::GetCursorPos([ref]$before)
    try {
        if (![RepairInput]::SetCursorPos($point.X,$point.Y)) { throw '无法定位标签组菜单' }
        [RepairInput]::mouse_event(8,0,0,0,[UIntPtr]::Zero)
        [RepairInput]::mouse_event(16,0,0,0,[UIntPtr]::Zero)
    } finally { [void][RepairInput]::SetCursorPos($before.X,$before.Y) }
    $buttons=@()
    for ($i=0;$i -lt 12 -and !$buttons.Count;$i++) {
        $buttons=@($window.FindAll($scope::Descendants,(Property $e::ControlTypeProperty $types::Button)) |
            Where-Object { $_.Current.Name -match '^(关闭标签页组|Close tab group)(?:\s|$)' })
        if (!$buttons.Count) { Start-Sleep -Milliseconds 75 }
    }
    if ($buttons.Count -ne 1 -or !(IsTarget (CurrentAddress $window))) { throw '未能核对关闭标签页组操作' }
    $buttons[0].GetCurrentPattern($invoke).Invoke()
}
function TrackChromeActivation($handle,$before,$tick,$selected) {
    # Some builds activate Chrome as a side effect of revealing or selecting a tab.
    if ($boundGroup -and $tick -ge 0 -and $before -ne $handle -and
        [RepairInput]::GetForegroundWindow() -eq $handle -and
        [RepairInput]::InputTick() -eq $tick -and $selected.Current.IsSelected) {
        $script:restoreForeground=$before
        $script:foregroundTarget=$handle
        if ($script:minimizedForCheck -eq $handle) { $script:previousFocus=$handle }
        return $handle
    }
    return $before
}
function RestoreCheckedWindow {
    if ($script:minimizedForCheck -and [RepairInput]::GetForegroundWindow() -eq $script:previousFocus) {
        [void][RepairInput]::ShowWindow($script:minimizedForCheck,7)
    }
    $script:minimizedForCheck=[IntPtr]::Zero
}
$closed=0
$found=0
$inspect=$env:DWD_REPAIR_INSPECT -eq '1'
$activate=$env:DWD_REPAIR_ACTIVATE -eq '1'
$activationMatch=$null
$observedWindow=$false
$addressGate=[Threading.Mutex]::new($false,'Local\DailyWorkDesk.DailyChromeTabAddress')
$addressGateHeld=$false
try {
try { $addressGateHeld=$addressGate.WaitOne(1500) }
catch [Threading.AbandonedMutexException] { $addressGateHeld=$true }
if (!$addressGateHeld) { throw '另一个工作正在核对日常 Chrome 标签' }
for ($pass=0;$pass -lt 12;$pass++) {
    $match=$null
    foreach ($window in @(BrowserWindows)) {
        $container=$window.FindFirst($scope::Descendants,(Property $e::ClassNameProperty 'TabContainer'))
        if (!$container) {
            if ($exhaustive -or $window.Current.Name -match $env:DWD_REPAIR_SERVICE) { throw '此浏览器窗口的标签栏暂无法读取' }
            continue
        }
        $observedWindow=$true
        $tabs=@(WindowTabs $window)
        if ($exhaustive) {
            if (!$tabs.Count) { throw '无法穷举 Chrome 标签，未确认全量标签数' }
            $headers=@($container.FindAll($scope::Children,(Property $e::ClassNameProperty 'TabGroupHeader')))
            foreach ($header in $headers) {
                $expanded=$null
                if (!$header.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern,[ref]$expanded) -or
                    $expanded.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Expanded) {
                    throw 'Chrome 有未能确认展开的标签组，未确认全量标签数'
                }
            }
            $candidates=$tabs
        } else {
            $candidates=@($tabs | Where-Object {
                if ($boundGroup) { MatchesWorkGroup $_ } else { $_.Name -match $env:DWD_REPAIR_SERVICE }
            })
        }
        if ($boundGroup) {
            $headers=@($container.FindAll($scope::Children,(Property $e::ClassNameProperty 'TabGroupHeader')))
            foreach ($header in $headers) {
                $name=$header.Current.Name
                if (!($name.StartsWith(('分组“'+$boundGroup+'”'),[StringComparison]::Ordinal) -or
                      $name.StartsWith(('Group "'+$boundGroup+'"'),[StringComparison]::Ordinal) -or
                      $name -ceq $boundGroup)) { continue }
                $size=[regex]::Match($name,'”\s*-\s*(\d+)\s*个标签页')
                if ($size.Success -and [int]$size.Groups[1].Value -gt $candidates.Count) {
                    throw '成员标签列表尚未完整显示，等待核对'
                }
                $expansion=$null
                if (!$header.TryGetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern,[ref]$expansion) -or
                    $expansion.Current.ExpandCollapseState -ne [Windows.Automation.ExpandCollapseState]::Expanded -or
                    !$candidates.Count) { throw '当前成员标签组暂未完整显示，等待核对' }
            }
        }
        if (!$candidates.Count) { continue }
        # Unattended deliveries may temporarily raise this window; the original foreground
        # window is restored in the outer finally. Non-automated callers keep the old rule.
        if ($script:autoForeground) { [void](EnsureForeground $window) }
        $active=@($tabs | Where-Object { $_.Tab.GetCurrentPattern($selection).Current.IsSelected })
        if ($active.Count -ne 1) { throw '无法核对 Chrome 当前标签，未切换标签' }
        $original=$active[0].Tab.GetCurrentPattern($selection)
        $last=$original
        $foreground=[RepairInput]::GetForegroundWindow()
        $hwnd=[IntPtr]$window.Current.NativeWindowHandle
        if ($boundGroup) {
            if ($window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Current.WindowVisualState -eq
                    [Windows.Automation.WindowVisualState]::Minimized) {
                $script:minimizedForCheck=$hwnd
                $script:previousFocus=$foreground
                $revealTick=[RepairInput]::InputTick()
                [void][RepairInput]::ShowWindow($hwnd,4)
                Start-Sleep -Milliseconds 160
                $foreground=TrackChromeActivation $hwnd $foreground $revealTick $original
            }
            $candidates=@($candidates | Sort-Object { !$_.Tab.GetCurrentPattern($selection).Current.IsSelected })
        }
        try {
            foreach ($entry in $candidates) {
                $tab=$entry.Tab
                $select=$tab.GetCurrentPattern($selection)
                if (!$last.Current.IsSelected -or [RepairInput]::GetForegroundWindow() -ne $foreground) {
                    throw '用户已切换窗口或标签，停止核对'
                }
                $selectionTick=-1
                if (!$select.Current.IsSelected) {
                    if ($boundGroup -and $foreground -ne $hwnd) { $selectionTick=[RepairInput]::InputTick() }
                    if (!$boundGroup -and $foreground -ne $hwnd) { throw '需前台化：当前无法核对日常 Chrome 的其他标签' }
                    $select.Select()
                    $last=$select
                    $foreground=TrackChromeActivation $hwnd $foreground $selectionTick $select
                }
                # Let Chrome publish the selected tab's address before classifying it.
                for ($i=0;$i -lt 10 -and !$select.Current.IsSelected;$i++) { Start-Sleep -Milliseconds 65 }
                if (!$select.Current.IsSelected) { throw '未能选择待核对的 Chrome 标签' }
                Start-Sleep -Milliseconds 120
                $address=CurrentAddress $window
                $foreground=TrackChromeActivation $hwnd $foreground $selectionTick $select
                if (!$select.Current.IsSelected -or [RepairInput]::GetForegroundWindow() -ne $foreground -or
                    (CurrentAddress $window) -cne $address) {
                    throw 'Chrome 标签或地址发生变化，等待复核'
                }
                if (!(IsTarget $address)) { continue }
                if ($inspect) {
                    $found++
                    if ($activate) { $activationMatch=@{ Window=$window; Select=$select } }
                    continue
                }
                $match=$entry
                break
            }
        } finally {
            if (!$match) {
                RestoreTab $original $last $foreground
                if ($boundGroup) { RestoreCheckedWindow; RestoreForegroundAfterInventory }
            }
        }
        if (!$match) { continue }
        if (!(MatchesWorkGroup $match) -or !$match.Tab.GetCurrentPattern($selection).Current.IsSelected -or !(IsTarget (CurrentAddress $window))) {
            throw '原页已切换，停止关闭'
        }
        if ($env:DWD_REPAIR_REQUIRE_IDLE -eq '1') {
            try { CheckIdle $window }
            catch {
                RestoreTab $original $last $foreground
                throw
            }
        }
        try {
            if ($boundGroup) {
                $request=$env:DWD_REPAIR_BINDING | ConvertFrom-Json
                if (!$request -or $request.target -cne $target) { throw '缺少本轮绑定凭据' }
                $bound=& $request.exe --gemini-sidecar-session $request.work $target $request.kind $request.item | Out-String
                if ($LASTEXITCODE -ne 0) { throw '本轮绑定已变化，未关闭标签' }
                $bound=$bound | ConvertFrom-Json
                if (!$bound.replaceDetachedTab -or $bound.workId -cne $request.work -or $bound.target -cne $target -or
                    $bound.botScope -cne $request.bot -or ($request.kind -eq 'reply' -and $bound.pending.BatchId -cne $request.item) -or
                    ($request.kind -eq 'direct' -and $bound.direct.Id -cne $request.item)) {
                    throw '本群 Bot、绑定或投递状态已变化，未关闭标签'
                }
                CheckIdle $window
            }
            $runtime=$match.Tab.GetRuntimeId() -join ','
            $single=$match.Group -and @($tabs | Where-Object {
                $_.Group -and [Windows.Automation.Automation]::Compare($_.Group,$match.Group)
            }).Count -eq 1
            $buttons=@($match.Tab.FindAll($scope::Descendants,(Property $e::ControlTypeProperty $types::Button)) |
                Where-Object { $_.Current.Name -match '^(关闭|Close)(?:\s+tab)?$' })
            if (!(MatchesWorkGroup $match) -or !$last.Current.IsSelected -or [RepairInput]::GetForegroundWindow() -ne $foreground -or
                !(IsTarget (CurrentAddress $window))) { throw '用户已切换窗口或标签，停止关闭' }
            if ($buttons.Count -eq 1) {
                $buttons[0].GetCurrentPattern($invoke).Invoke()
            } elseif ($single -and !$boundGroup) { CloseGroup $window $match.Group }
            else { throw '未能唯一找到原标签的关闭按钮' }
        } catch {
            if ($boundGroup) { RestoreTab $original $last $foreground }
            throw
        }
        $remaining=$true
        for ($i=0;$i -lt 14 -and $remaining;$i++) {
            Start-Sleep -Milliseconds 100
            try {
                $remaining=@(WindowTabs $window | Where-Object { ($_.Tab.GetRuntimeId() -join ',') -eq $runtime }).Count -ne 0
            } catch [Windows.Automation.ElementNotAvailableException] { $remaining=$false }
        }
        if ($remaining) { throw 'Chrome 尚未确认目标标签已关闭' }
        $closed++
        if ($boundGroup -and [RepairInput]::GetForegroundWindow() -eq $foreground) {
            try {
                if (!$original.Current.IsSelected) { $original.Select() }
            } catch [Windows.Automation.ElementNotAvailableException] {}
        }
        RestoreCheckedWindow
        if ($boundGroup) { RestoreForegroundAfterInventory }
        break
    }
    if (!$match) {
        if (!$observedWindow) { throw '未能读取日常 Chrome 标签栏' }
        $activated=$false
        if ($activate -and $found -eq 1 -and $activationMatch) {
            $window=$activationMatch.Window
            $targetSelection=$activationMatch.Select
            $hwnd=[IntPtr]$window.Current.NativeWindowHandle
            if ($script:autoForeground) { [void](EnsureForeground $window) }
            $foreground=[RepairInput]::GetForegroundWindow()
            if (!$targetSelection.Current.IsSelected) {
                if ($foreground -ne $hwnd) { throw '需前台化：请先显示该绑定页面所在的日常 Chrome 窗口' }
                $active=@(WindowTabs $window | Where-Object { $_.Tab.GetCurrentPattern($selection).Current.IsSelected })
                if ($active.Count -ne 1) { throw '未能核对当前标签，未切换' }
                $original=$active[0].Tab.GetCurrentPattern($selection)
                $targetSelection.Select()
                try {
                    for ($i=0;$i -lt 8 -and !$targetSelection.Current.IsSelected;$i++) { Start-Sleep -Milliseconds 75 }
                    if (!$targetSelection.Current.IsSelected -or [RepairInput]::GetForegroundWindow() -ne $foreground -or
                        !(IsTarget (CurrentAddress $window))) { throw '绑定原页或前台窗口已变化，停止切换' }
                } catch {
                    RestoreTab $original $targetSelection $foreground
                    throw
                }
            } elseif (!(IsTarget (CurrentAddress $window))) { throw '绑定原页地址已变化' }
            $activated=$true
        }
        @{Closed=$closed;Found=$found;Activated=$activated;AutoForeground=($script:restoreForeground -ne [IntPtr]::Zero)}|ConvertTo-Json -Compress; exit 0
    }
}
throw '关闭次数达到上限，停止恢复'
} finally {
    RestoreCheckedWindow
    if (!($env:DWD_REPAIR_KEEP_ACTIVATED -eq '1' -and $activated)) { RestoreForegroundAfterInventory }
    if ($addressGateHeld) { $addressGate.ReleaseMutex() }
    $addressGate.Dispose()
}
"""


def daily_tab_operation(profile, model, target, timeout, require_idle=False, inspect=False,
                        activate=False, auto_foreground=False, detail=False, exhaustive=False, keep_activated=False,
                        detached_group=None, discard_stale=False, binding=None):
    if detached_group is not None:
        if (model != "Gemini" or not is_default_chrome(profile) or not require_idle or
            not detached_group.startswith("DailyWorkDesk-") or not detached_group[len('DailyWorkDesk-'):].strip() or
            any(ord(c) < 32 for c in detached_group) or len(detached_group) > 80 or
            auto_foreground or activate or exhaustive):
            raise ConfigurationError("invalid-detached-tab-scope")
        check_target(model, target)
    env = dict(os.environ, DWD_REPAIR_PROFILE=os.path.abspath(profile).rstrip(os.sep),
               DWD_REPAIR_GROUP=detached_group or "",
               DWD_REPAIR_BINDING=json.dumps(binding) if binding is not None else "",
               DWD_REPAIR_STALE_TEXT="1" if detached_group and discard_stale else "0",
               DWD_REPAIR_TARGET=target, DWD_REPAIR_REQUIRE_IDLE="1" if require_idle else "0",
               DWD_REPAIR_INSPECT="1" if inspect or activate else "0",
               DWD_REPAIR_ACTIVATE="1" if activate else "0",
               DWD_REPAIR_AUTO_FOREGROUND="1" if auto_foreground else "0",
               DWD_REPAIR_EXHAUSTIVE="1" if exhaustive else "0",
               DWD_REPAIR_KEEP_ACTIVATED="1" if keep_activated else "0",
               DWD_REPAIR_SERVICE=r"(?:^| - )(?:Google )?Gemini(?:$| - )"
               if model == "Gemini" else r"(?:^| - )DeepSeek(?:$| - )")
    checked = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", WINDOW_TAB_REPAIR],
                             env=env, capture_output=True, timeout=timeout,
                             creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if checked.returncode:
        details = checked.stderr.decode("utf-8-sig", errors="replace")
        reason = next((line.strip() for line in details.splitlines() if re.search(r"[\u4e00-\u9fff]", line)), "")
        raise ModelUnavailable("绑定标签核对未确认" + (" · " + reason[:100] if reason else ""))
    parsed = json.loads(checked.stdout.decode("utf-8-sig"))
    if detail:
        return parsed
    return parsed["Activated" if activate else "Found" if inspect else "Closed"]


def close_bound_tabs(profile, model, target, timeout=45, require_idle=False):
    check_target(model, target)
    if is_default_chrome(profile):
        return daily_tab_operation(profile, model, target, timeout, require_idle)

    endpoint = ensure_dedicated_chrome(profile, background=True)
    host = urlsplit(endpoint).netloc
    def browser_pages():
        return [tab for tab in local_debug_json(host, "/json/list") if tab.get("type") == "page"]

    def matches():
        return [tab for tab in browser_pages() if
                (same_gemini_conversation(tab.get("url", ""), target) if model == "Gemini" else
                 tab.get("url") in (target, target + "/"))]

    pages = matches()
    inspector = ExistingConversationTab(profile) if model == "Gemini" and require_idle else None
    verified = {}
    if inspector is not None:
        for page in pages:
            _, state = inspector.read(target, GEMINI_RECOVERY_VIEW, exact=True, page_id=page["id"], allow_slash=True)
            if not state or not state["safe"] or state["active"]:
                raise ModelUnavailable("绑定原页仍在生成、有草稿或无法核对，保留原页")
            verified[page["id"]] = state
        # Closing the only page would otherwise close the Chrome window.
        current = browser_pages()
        if current and all(page["id"] in verified for page in current):
            background_chrome_target(endpoint, "about:blank")
    client = build_opener(ProxyHandler({}), NoRedirect())
    for page in pages:
        page_id = page.get("id", "")
        if not re.fullmatch(r"[A-Fa-f0-9]{32}", page_id) or profile_debug_endpoint(profile) != endpoint:
            raise ModelUnavailable("专用 Chrome 标签实例已变化，等待核对")
        if not any(current["id"] == page_id for current in matches()):
            raise ModelUnavailable("专用 Chrome 原页发生变化，等待核对")
        if inspector is not None:
            try:
                inspector.read(target, GEMINI_RECOVERY_VIEW, exact=True, page_id=page_id,
                               recovery_close_if=verified[page_id], allow_slash=True)
            except TabNotObservable:
                pass  # Verify closure from this same Chrome instance below.
        else:
            with client.open("http://" + host + "/json/close/" + page_id, timeout=3):
                pass
    for _ in range(15):
        if profile_debug_endpoint(profile) != endpoint:
            raise ModelUnavailable("专用 Chrome 实例已变化，等待核对")
        if not matches():
            return len(pages)
        time.sleep(.1)
    raise ModelUnavailable("专用 Chrome 尚未确认目标标签已关闭")


class GeminiSidecarReader:
    def __init__(self, profile, cursors=None, allow_window_fallback=True, recover_completed_copy=False,
                 preview_reader=None):
        self.profile = profile
        self.cursors = cursors
        self.allow_window_fallback = allow_window_fallback
        self.recover_completed_copy = recover_completed_copy
        self.preview_reader = preview_reader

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

    def evaluate(self, target, body):
        check_target("Gemini", target)
        count, raw = ExistingConversationTab(self.profile).read(
            target, "()=>{" + body + "}", exact=True, allow_slash=True)
        if count != 1 or not isinstance(raw, str):
            raise TabNotObservable("等待绑定原页唯一连接")
        return raw

    def capture_generated_image_previews(self, target, images):
        if self.preview_reader is None:
            return []
        return self.preview_reader.capture_generated_image_previews(target, images)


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
            function explicitPreviewName(chip){
                return chip.getAttribute('data-file-name') ||
                    chip.querySelector('[data-file-name]')?.getAttribute('data-file-name');
            }

            function documentPreviewMatches(chip,name){
                if(imageNames.includes(name) || previewImage(chip)) return false;
                const suffix=name.match(/\.[^.\s]+$/)?.[0];
                if(!suffix) return false;
                const stored=explicitPreviewName(chip);
                if(stored) return stored===name;
                const stem=name.slice(0,-suffix.length);
                const shown=(chip.innerText || '').trim().split(/\r?\n/)[0];
                if(shown===name || shown===stem) return true;
                const halves=shown.split(/\.{3}|…/);
                if(halves.length!==2) return false;
                const [prefix,end]=halves;
                const withoutSuffix=end.endsWith(suffix) ? end.slice(0,-suffix.length) : end;
                return prefix.length+withoutSuffix.length>=4 &&
                    [prefix,withoutSuffix].every(part=>!part || part.length>=2) &&
                    prefix.length+withoutSuffix.length<=stem.length && stem.startsWith(prefix) && stem.endsWith(withoutSuffix);
            }

            function previewOrder(){
                if(chips.length!==expected.length || chips.some(n=>n.querySelector('.loading,[aria-busy="true"]'))) return null;
                const draft=window.__dailyWorkDeskOwnedDraft;
                const selected=draft?.key===key && draft.editor===editor && draft.selectedFiles;
                const expectedSorted=expected.slice().sort();
                const picked=Array.isArray(selected) && selected.length===expected.length &&
                    selected.slice().sort().every((n,i)=>n===expectedSorted[i]);
                const available=chips.slice(), order=[];
                const known=draft?.dailyVerifiedChips || [];
                const displayedName=chip=>explicitPreviewName(chip) || chipName(chip);
                const fullNames=available.map(displayedName);
                for(const name of expected){
                    const matches=available.filter(chip=>{
                        const label=displayedName(chip), previous=known[order.length];
                        if(previous?.src) return previous.src===previewImage(chip);
                        if(known.some(x=>x!==previous && (x.chip===chip || (x.src && x.src===previewImage(chip))))) return false;
                        if(label===name) return true;
                        if(!picked || explicitPreviewName(chip) || expected.includes(label)) return false;
                        if(imageNames.includes(name) && (imageNames.length===1 || draft.dailySequential && order.length===known.length) &&
                            /^(?:|image(?: preview)?|图片(?:预览)?|预览图片)$/i.test(label.trim()) && previewImage(chip))
                            return true;
                        const candidates=expected.filter(file=>documentPreviewMatches(chip,file) &&
                            (file===name || !fullNames.includes(file)));
                        return candidates.length===1 && candidates[0]===name && !fullNames.includes(name);
                    });
                    if(matches.length!==1) return null;
                    order.push(matches[0]);
                    available.splice(available.indexOf(matches[0]),1);
                }
                return order;
            }
"""


GEMINI_REGISTERED_IMAGE = r"""
    function registeredImageUploadToggle(){
        const labels=/^(?:上传和工具|Upload and tools|Add files(?: and tools)?)$/i;
        const buttons=[...form.querySelectorAll('button,[role=button]')].filter(n=>
            n.isConnected && !n.disabled && n.getAttribute('aria-disabled')!=='true' &&
            n.getClientRects().length && !n.closest('[hidden],[aria-hidden=true]') &&
            [n.getAttribute('aria-label'),n.title,n.innerText].some(s=>labels.test((s||'').trim())));
        return buttons.length===1 ? buttons[0] : null;
    }
    function registeredImageInputs(mime,name,allowOccupied=false){
        const extension=name.includes('.') ? '.'+name.split('.').pop().toLowerCase() : '';
        return [...form.querySelectorAll('input[type=file]')].filter(input=>{
            if(!input.isConnected || input.disabled || input.webkitdirectory || (!allowOccupied && input.files?.length)) return false;
            const accepted=input.accept.toLowerCase().split(',').map(value=>value.trim()).filter(Boolean);
            return !accepted.length || accepted.includes(extension) || accepted.includes(mime) || accepted.includes('image/*');
        });
    }
    function registeredImageExcluded(node){
        return editor.contains(node) || node.closest('user-query,model-response,[hidden],[aria-hidden=true]');
    }
    function registeredImagePreviewLabel(label){
        return /^(?:所上传图片的预览|上传的图片的预览|上传图片的预览|预览已上传的图片|preview of (?:the )?uploaded image|uploaded image preview)$/i
            .test((label || '').trim().replace(/\s+/g,' '));
    }
    function registeredImagePreviewLinks(){
        return [...form.querySelectorAll('a[href]')].filter(link=>link.getClientRects().length && !registeredImageExcluded(link) &&
            (registeredImageCard(link) || registeredImageRemoveCard(link)) &&
            [link.getAttribute('aria-label'),link.getAttribute('title'),link.textContent,
                ...[...link.querySelectorAll('img[alt]')].map(img=>img.getAttribute('alt'))].some(registeredImagePreviewLabel));
    }
    function registeredImageLinkSource(link){
        if(link.closest('[aria-disabled="true"],[inert]')) return '';
        const href=link.getAttribute('href');
        if(!href || !/^(https:\/\/|blob:https:\/\/)/i.test(href)) return '';
        try {
            const url=new URL(href);
            return url.username || url.password || url.origin==='null' ? '' : url.href;
        } catch {
            return '';
        }
    }
    function registeredImageHasReadyState(card){
        return [card.getAttribute('data-upload-state'),card.getAttribute('data-upload-status')]
            .some(value=>/^(?:uploaded|ready|complete|completed|success)$/i.test(value || ''));
    }
    function registeredImageLoaded(img){
        return !!(img.currentSrc || img.src) && img.complete && img.naturalWidth>=1 && img.naturalHeight>=1;
    }
    function registeredImageCandidates(){
        const links=registeredImagePreviewLinks();
        const images=[...form.querySelectorAll('img')].filter(img=>{
            if(registeredImageExcluded(img)) return false;
            const card=chips.find(chip=>chip.contains(img)) || registeredImageCard(img);
            if(!img.getClientRects().length && !(card?.getClientRects().length &&
                registeredImageHasReadyState(card) && registeredImagePreviewLabel(img.getAttribute('alt')))) return false;
            return !!card || (/^(blob:|data:image\/)/i.test(img.currentSrc || img.src) && !!registeredImageRemoveCard(img));
        });
        const linkPreviews=links.filter(link=>{
            const nested=images.filter(img=>link.contains(img));
            return nested.length<=1 && (registeredImageLinkSource(link) || !nested.some(registeredImageLoaded));
        });
        return [...images.filter(img=>!linkPreviews.some(link=>link.contains(img))),...linkPreviews];
    }
    function registeredImageCard(preview){
        const chip=chips.find(node=>node.contains(preview) && !node.contains(editor));
        if(chip) return chip;
        for(let node=preview.parentElement;node && node!==form && !node.contains(editor);node=node.parentElement){
            if(node.hasAttribute('data-file-name') || /attachment|file[-_ ]preview|image[-_ ]preview|附件|图片预览/i.test(
                [node.getAttribute('data-testid'),node.getAttribute('data-test-id'),node.getAttribute('aria-label')].join(' ')))
                return node;
        }
        return null;
    }
    function registeredImageRemoveCard(preview){
        for(let node=preview.parentElement;node && node!==form && !node.contains(editor);node=node.parentElement){
            const remove=[...node.querySelectorAll('button,[role=button]')].filter(button=>
                button.getClientRects().length && /^(?:(?:remove|delete)\s+(?:attachment|image|file)\b|(?:移除|删除)(?:附件|图片|文件))/i.test(
                    (button.getAttribute('aria-label') || button.title || '').trim()));
            if(remove.length===1) return node;
        }
        return null;
    }
    function registeredImageFileNameMatches(label,name){
        if(label===name) return true;
        const parts=label.split(/…|\.\.\./);
        return parts.length===2 && !!(parts[0] || parts[1]) &&
            name.startsWith(parts[0]) && name.endsWith(parts[1]);
    }
    function registeredImageNameMatches(label,name,previewAlias){
        label=(label || '').trim().replace(/^(?:(?:remove|delete)\s+(?:(?:image|attachment|file)[:\s]+)?|移除(?:图片|附件|文件)?[：:\s]*|删除(?:图片|附件|文件)?[：:\s]*)/i,'');
        if(/…|\.\.\./.test(label)) return registeredImageFileNameMatches(label,name);
        return label===name || !!previewAlias && previewAlias.test(label) ||
            !/\.[a-z0-9]{2,10}(?=$|[\s)])/i.test(label);
    }
    function registeredImagePreview(draft,key,name,lock=false){
        if(!draft || draft.key!==key || draft.editor!==editor || draft.form!==form ||
            draft.epoch!==String(performance.timeOrigin) || draft.unownedFileSelection || draft.clicked ||
            !draft.imageBaseline || !draft.verifiedFileHandoff || draft.selectedFiles?.length!==1 ||
            draft.selectedFiles[0]!==name || draft.verifiedFileHandoff.file.name!==name)
            return 'DWD_ATTACHMENT_CONFLICT_OWNER';
        const candidates=registeredImageCandidates();
        if(candidates.length>1 || chips.length>1) return 'DWD_ATTACHMENT_CONFLICT_MULTIPLE';
        if(candidates.some(node=>draft.imageBaseline.has(node))) return 'DWD_ATTACHMENT_CONFLICT_BASELINE';
        const preview=candidates[0];
        if(!preview) return draft.registeredImage ? 'DWD_ATTACHMENT_WAIT_REMOUNT' : 'DWD_ATTACHMENT_WAIT';
        if(chips.some(chip=>!chip.contains(preview))) return 'DWD_ATTACHMENT_CONFLICT_CARD';
        const card=chips[0] || registeredImageCard(preview) || registeredImageRemoveCard(preview);
        if(!card || !form.contains(card) || card.contains(editor) || !card.contains(preview))
            return 'DWD_ATTACHMENT_CONFLICT_CARD';
        if(draft.imageBaseline.has(card)) return 'DWD_ATTACHMENT_CONFLICT_BASELINE';
        const isLink=preview.tagName==='A';
        const src=isLink ? registeredImageLinkSource(preview) : preview.currentSrc || preview.src;
        // Gemini can label the rendered local PNG preview as JPEG while the selected File remains PNG.
        const previewAlias=draft.verifiedFileHandoff.file.type==='image/png' && /\.png$/i.test(name) &&
            /^blob:https:\/\/gemini\.google\.com\//i.test(src) ?
            {test:label=>label.slice(0,label.lastIndexOf('.'))===name.slice(0,-4) && /\.jpe?g$/i.test(label)} : null;
        const verified=draft.registeredImage;
        if(verified && ((preview!==verified.preview && verified.preview.isConnected) ||
            (card!==verified.card && verified.card.isConnected))) return 'DWD_ATTACHMENT_CONFLICT_CARD';
        const previewNodes=isLink ? [preview,...preview.querySelectorAll('img')] : [preview];
        const explicitNames=[...previewNodes,card,...card.querySelectorAll('[data-file-name]')]
            .map(node=>(node.getAttribute('data-file-name') || '').trim()).filter(Boolean);
        const descriptions=[preview,card].flatMap(node=>(node.getAttribute('aria-describedby') || '')
            .split(/\s+/).filter(Boolean).map(id=>document.getElementById(id)?.textContent));
        const labels=[...previewNodes.flatMap(node=>['alt','title','aria-label'].map(name=>node.getAttribute(name))),
            isLink ? preview.textContent : null,card.getAttribute('title'),card.getAttribute('aria-label'),
            ...descriptions,...chips.map(chipName),
            ...[...card.querySelectorAll('button[aria-label],button[title]')].map(node=>node.getAttribute('aria-label') || node.title)];
        if(explicitNames.some(label=>!registeredImageFileNameMatches(label,name) && !previewAlias?.test(label)) ||
            labels.some(label=>!registeredImageNameMatches(label,name,previewAlias))) return 'DWD_ATTACHMENT_CONFLICT_NAME';
        if(verified && src!==verified.src){
            if(preview===verified.preview && src && !/^(?:blob:https:\/\/|https:\/\/|data:image\/)/i.test(src))
                return 'DWD_ATTACHMENT_CONFLICT_SOURCE';
            return 'DWD_ATTACHMENT_WAIT_SOURCE';
        }
        // Within this page, a live blob URL names the same bytes after a node remount.
        if(verified && (preview!==verified.preview || card!==verified.card) && !/^blob:https:\/\//i.test(src))
            return 'DWD_ATTACHMENT_WAIT_REMOUNT';
        const blocked='.loading,.upload-error,[aria-busy="true"],[role="progressbar"],'+
            ['uploading','pending','loading','processing','error','failed'].flatMap(state=>
                ['state','status'].map(attribute=>`[data-upload-${attribute}="${state}" i]`)).join(',');
        if(preview.closest(blocked) || card.querySelector(blocked) ||
            !(isLink ? src : registeredImageLoaded(preview) ||
                registeredImageHasReadyState(card) && registeredImagePreviewLabel(preview.getAttribute('alt'))))
            return 'DWD_ATTACHMENT_WAIT';
        if(lock) draft.registeredImage={preview,card,src};
        return 'DWD_ATTACHMENT_VERIFIED';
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


def daily_bound_tab_count(profile, target, allow_visible_inventory=False, auto_foreground=False, exhaustive=False):
    try:
        pages = chrome_page_inventory(profile)
        return sum(page.get("type") == "page" and same_gemini_conversation(page.get("url", ""), target)
                   for page in pages)
    except (OSError, ValueError):
        pass
    if allow_visible_inventory:
        return daily_tab_operation(profile, "Gemini", target, 10, inspect=True,
                                   auto_foreground=auto_foreground, exhaustive=exhaustive)
    raise ModelUnavailable("未能静默核对该绑定网址在日常 Chrome 的所有标签")


def missing_daily_upload_page(profile, target, auto_foreground=False):
    try:
        # Background diagnostics never switch visible tabs, even if Chrome happens
        # to be focused. A visible inventory is a separate explicit operation.
        count = daily_bound_tab_count(profile, target, allow_visible_inventory=auto_foreground,
                                     auto_foreground=auto_foreground)
    except ModelUnavailable:
        return ("日常 Chrome 的工作台连接中未找到绑定原页，无法后台核对其他标签。"
                "原页已打开时请将其纳入当前连接；确认未打开时可用工作台「绑定对话 → Gemini → 打开对话」",
                "binding-inventory-unavailable")
    if count == 0:
        return ("日常 Chrome 中未打开绑定原页，请使用工作台「绑定对话 → Gemini → 打开对话」",
                "binding-page-absent")
    if count == 1:
        return ("日常 Chrome 已有一个绑定原页，请将此页纳入当前工作台连接",
                "binding-page-unmanaged")
    return ("日常 Chrome 中有多个绑定原页，请确认并仅保留一个纳入当前工作台连接",
            "binding-page-duplicate")


def daily_external_tabs(rows, profile, target, allow_visible_inventory=False, auto_foreground=False):
    """An extension lists its own group only; compare the exact bound URL."""
    managed = sum(same_gemini_conversation(url, target) for url in
                  re.findall(r"(?m)^- \d+:[^\r\n]*\((https://[^\s]+)\)[ \t\r]*$", rows))
    actual = daily_bound_tab_count(profile, target, allow_visible_inventory, auto_foreground)
    if actual < managed:
        raise ModelUnavailable("日常 Chrome 绑定原页清单已变化，等待复核")
    return actual > managed


def registered_resume_mode(resume, *, last_attempt, attempt_epoch, page_epoch, previous_attempt, stale_draft):
    """Classify one server-authorized upload resume after bound-page preflight.

    Ready without an owner means preflight verified the composer is empty. A
    live DOM owner may only be reused for the exact approved attempt. When the
    server has not started a resumed attempt yet, a verified empty composer may
    stage the same registered file again, not replay any previous click.
    """
    if not resume:
        return "normal"
    started = resume.get("StartedAttemptId")
    expected = started or resume.get("FromAttemptId")
    if not expected or expected != last_attempt or not page_epoch or page_epoch != attempt_epoch or page_epoch != resume.get("PageEpoch"):
        return "blocked"
    if previous_attempt:
        return "reuse" if not stale_draft and previous_attempt == expected else "blocked"
    return "restage" if not stale_draft and not started else "blocked"


class BoundGeminiCommand:
    """Only select a tab the operator assigned to this persistent MCP connection."""
    def __init__(self, reader, background=False):
        self.reader = reader
        self.background = background
        self.external_activated = False
        self.upload_observation = None
        self.registered_single_image = False
        self.retry_upload_from = None
        self.upload_hashes = None

    def select(self, target, open_missing=False, restore_missing=False, confirmed_closed=False,
               repair_external=False, allow_visible_inventory=False, require_current=False,
               keep_recovery_marker=False, auto_foreground=False):
        check_target("Gemini", target)
        self.selection_detail = None
        refusal_reopens = getattr(self.reader, "fixed_refusal_reopens", {})
        refusal_marker = refusal_reopens.get(target)
        recovering_refusal = bool(refusal_marker and refusal_marker.exists())
        if recovering_refusal:
            repair_external = False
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
            if now - self.reader.daily_open_attempts.get(target, float("-inf")) < 60:
                self.selection_detail = "上次打开回执待核对，继续核对绑定原页"
                return False
            # Missing in this connection never establishes absence in other Chrome groups.
            if not hasattr(self.reader, "daily_inventory_hold"):
                self.reader.daily_inventory_hold = {}
            cooldown = self.reader.daily_inventory_hold.get(target, 0)
            if target in self.reader.opened_bound_conversations and not restore_missing:
                return False
            if not confirmed_closed:
                if now < cooldown:
                    self.selection_detail = "绑定原页正在核对，等待本轮恢复"
                    return False
                try:
                    outside = daily_external_tabs(rows, self.reader.profile, target,
                                                 allow_visible_inventory, auto_foreground)
                except (OSError, RuntimeError, subprocess.TimeoutExpired) as exc:
                    self.selection_detail = str(exc) if isinstance(exc, ModelUnavailable) else "无法确认日常 Chrome 中该绑定网址的标签数量"
                    return False
            else:
                outside = False
            if outside:
                self.selection_detail = "此绑定原页已在其他 Chrome 分组，请在当前连接中接管现有标签"
                if not repair_external or not allow_visible_inventory:
                    return False
                try:
                    self.external_activated = daily_tab_operation(
                        self.reader.profile, "Gemini", target, 12, activate=True)
                except (ModelUnavailable, OSError, subprocess.TimeoutExpired) as exc:
                    self.selection_detail = str(exc) if isinstance(exc, ModelUnavailable) else "日常 Chrome 原标签核对未确认"
                if self.external_activated:
                    self.selection_detail = "已显示组外的绑定原页；投递需接管该现有标签"
                return False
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
            if require_current:
                self.selection_detail = "Gemini 原页需前台化，等待恢复"
                return False
            self.reader.tool("browser_tabs", {"action": "select", "index": int(matches[0])})
        if refusal_marker and not keep_recovery_marker:
            refusal_marker.unlink(missing_ok=True)
            refusal_reopens.pop(target, None)
        return True

    def select_explicit(self, target, repair_external=False, singleton_count=None):
        strict = singleton_count is not None
        if strict:
            self.reader.initialize()
            listed = self.reader.tool("browser_tabs", {"action": "list"})
            self.match_count = sum(same_gemini_conversation(url, target) for url in
                re.findall(r"(?m)^- \d+:[^\r\n]*\((https://[^\s]+)\)[ \t\r]*$", listed))
            if self.match_count != singleton_count or daily_bound_tab_count(
                    self.reader.profile, target, True, False, exhaustive=True) != singleton_count:
                self.selection_detail = "无法同时核实整个日常 Chrome 与当前连接的原页清单；保留现有标签"
                return False
        managed = getattr(self.reader, "opened_bound_conversations", None) is not None
        selected = self.select(target, open_missing=managed, restore_missing=managed,
                               repair_external=repair_external and not strict, allow_visible_inventory=True)
        if selected or not managed or self.match_count < 2:
            return selected
        # An explicit connection can encounter a restored duplicate of the
        # same conversation. Reuse it only after checking both pages.
        code = ("async page=>{const target=" + json.dumps(target) + ";const expected=" +
                json.dumps(singleton_count) + ";" + r"""
                const matches=page.context().pages().filter(p=>{
                    const url=new URL(p.url());
                    return !url.hash && !url.username && !url.password &&
                        url.origin+url.pathname.replace(/\/$/,'')===target;
                });
                if(matches.length<2 || (expected!==null && (matches.length!==expected ||
                        matches.some(p=>p.url()!==target && p.url()!==target+'/')))) return 'DWD_TABS_CHANGED';
                const read=async p=>p.evaluate(async()=>{const state=await (""" + RESTORED_VIEW + r""")();
                    const owned=window.__dailyWorkDeskOwnedDraft;
                    if(!state?.idle || (owned && !owned.clicked && !owned.released)) return null;
                    return JSON.stringify(state.history);
                });
                const keep=matches.includes(page)?page:matches[0];
                const history=await read(keep);
                if(!history) return 'DWD_TABS_CHANGED';
                const others=matches.filter(p=>p!==keep);
                if(expected!==null){
                    for(const other of others){
                        if(await read(other)!==history) return 'DWD_TABS_CHANGED';
                    }
                }
                for(const other of others){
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

    def control_guard(self, target):
        handle = getattr(self.reader, "gemini_control_proof", None)
        if handle is None:
            return ""
        if handle["Target"] != target or bound_gemini_control(self.reader.profile, target,
                getattr(self.reader, "debug_endpoint", None)) != handle:
            raise TabNotObservable("同一原页的浏览器句柄或文档代次变化，请重新核对",
                                   observation_code="binding-control-unverified")
        return "if(String(performance.timeOrigin)!==" + json.dumps(handle["DocumentEpoch"]) + ")throw Error('Tab changed');"

    def evaluate(self, target, body):
        if self.background:
            return self.evaluate_bound(target, body)
        check_target("Gemini", target)
        guard = gemini_location_guard("location.href", target)
        return self.reader.tool("browser_evaluate", {"function": "()=>{" + guard + self.control_guard(target) + body + "}"})

    def extract(self, target):
        if self.background and getattr(self.reader, "debug_endpoint", False) is None:
            with self.rendered(target, optional=True):
                return decode_extraction(self.evaluate(target, "return (" + EXTRACT + ")(true);"))
        return decode_extraction(self.evaluate(target, "return (" + EXTRACT + ")(true);"))

    def extract_passive(self, target):
        if getattr(self.reader, "debug_endpoint", False) is None:
            with self.rendered(target, optional=True):
                return decode_extraction(self.evaluate_bound(target, "return (" + EXTRACT + ")(true);"))
        return decode_extraction(self.evaluate_bound(target, "return (" + EXTRACT + ")(true);"))

    def composer_snapshot(self, target):
        # No transcript extraction, attachment-history lookup or synthetic user rows.
        result = self.evaluate(target, GEMINI_FORM_PROBE + r"""
            const state = streaming ? 'BUSY' : editor && form ? 'READY' : 'WAIT';
            return 'DWD_COMPOSER_'+state+'_'+String(performance.timeOrigin)+'_END';""")
        match = re.search(r'DWD_COMPOSER_(READY|BUSY|WAIT)_([0-9.]+)_END', result.split('### Ran', 1)[0])
        state, epoch = match.groups() if match else ("WAIT", None)
        return {"Thread": target, "State": {"READY": "已同步", "BUSY": "生成中", "WAIT": "等待绑定原页输入区就绪"}[state],
                "ComposerOnly": True, "PageEpoch": epoch, "Messages": [], "ReceiptHistorySafe": False}

    def dismiss_bound_attachment_viewer(self, target):
        result = self.evaluate_bound(target, NATIVE_CLICK_WAIT + GEMINI_ACTIVE + r"""
            const visible=node=>node.getClientRects().length && !node.closest('[hidden],[aria-hidden=true]');
            const dialogs=[...document.querySelectorAll('[role=dialog],[aria-modal=true]')].filter(visible);
            const viewers=dialogs.filter(node=>node.matches('.drive-viewer,[data-test-id="drive-viewer"],drive-viewer'));
            if(!viewers.length) return 'DWD_NO_VIEWER';
            if(viewers.length!==1 || dialogs.some(node=>node!==viewers[0] && !node.contains(viewers[0])) ||
                geminiIsGenerating() || priorNativeClickPending()) return 'DWD_VIEWER_WAIT';
            const viewer=viewers[0];
            const back=[...viewer.querySelectorAll('button,[role=button]')].filter(button=>visible(button) &&
                !button.disabled && button.getAttribute('aria-disabled')!=='true' &&
                (/^(?:返回(?:对话|聊天)?|关闭(?:文件|图片)?预览|关闭查看器|关闭|Back(?: to (?:chat|conversation))?|Close(?: (?:preview|viewer))?)$/i
                    .test((button.getAttribute('aria-label') || button.title || '').trim()) ||
                    !!button.querySelector('mat-icon[data-mat-icon-name="arrow_back"],mat-icon[data-mat-icon-name="close"]')));
            if(back.length!==1) return 'DWD_VIEWER_WAIT';
            back[0].click();
            return 'DWD_VIEWER_DISMISSED';""").split('### Ran', 1)[0]
        if '"DWD_VIEWER_DISMISSED"' in result:
            return "dismissed"
        if '"DWD_VIEWER_WAIT"' in result:
            return "waiting"
        return None

    def evaluate_bound(self, target, body):
        check_target("Gemini", target)
        self.reader.initialize()
        code = ("async page=>{const target=" + json.dumps(target) + ";" + r"""
            const matches=page.context().pages().filter(tab=>{
                const address=new URL(tab.url());
                return !address.hash && !address.username && !address.password &&
                    address.origin+address.pathname.replace(/\/$/,'')===target;
            });
            if(matches.length!==1) return 'DWD_PASSIVE_TAB_COUNT_'+matches.length+'_END';
            const bound=matches[0];
            return await bound.evaluate(expectedUrl=>{
                if(location.href!==expectedUrl) return 'DWD_PASSIVE_TAB_CHANGED';
                try {""" + gemini_location_guard("location.href", target) + """
                } catch {return 'DWD_PASSIVE_TAB_CHANGED';}""" + self.control_guard(target) + body + "},bound.url());}")
        result = self.reader.tool("browser_run_code_unsafe", {"code": code})
        status = result.split("### Ran", 1)[0]
        missing = re.search(r'"DWD_PASSIVE_TAB_COUNT_(\d+)_END"', status)
        if missing:
            raise TabNotObservable("等待当前 Chrome 连接中唯一的绑定原对话（当前 " + missing.group(1) + " 个）",
                                   match_count=int(missing.group(1)))
        if '"DWD_PASSIVE_TAB_CHANGED"' in status:
            raise TabNotObservable("绑定原页地址发生变化，等待重新核对", observation_code="page-changed")
        return result

    def capture_generated_image_previews(self, target, images):
        check_target("Gemini", target)
        code = "async page=>{const target=" + json.dumps(target) + ", images=" + json.dumps(images) + ";" + r"""
          const tabs=page.context().pages().filter(tab=>{
            const u=new URL(tab.url());
            return !u.username && !u.password && !u.hash && u.origin+u.pathname.replace(/\/$/,'')===target;
          });
          if(tabs.length!==1) return null;
          const bound=tabs[0];
          const pageUrl=bound.url();
          const results=[];
          for(const [replyId, index, expectedSource] of images){
            let image=null, preview=null;
            try{
              if(bound.url()!==pageUrl || !/^r_[0-9a-f]{8,64}$/i.test(replyId)) break;
              const body=bound.locator('[id="model-response-message-content'+replyId+'"]');
              if(await body.count()!==1){results.push(null);continue;}
              image=await body.evaluateHandle((root,slot)=>[...root.querySelectorAll('img')]
                .filter(img=>img.getClientRects().length && !img.closest('[hidden],[aria-hidden="true"]') &&
                    (img.matches('generated-image img,generated-image-viewer img,img[data-generated-image]') ||
                     /(?:AI\s*生成|\bAI[ -]generated\b)/i.test(img.getAttribute('alt')||'')))[slot] || null,index);
              const element=image.asElement();
              if(!element || !await element.isVisible()){results.push(null);continue;}
              const address=await image.evaluate(img=>img.complete && img.naturalWidth>0 ?
                  img.currentSrc || img.getAttribute('src') : null);
              if(!address || (expectedSource && address!==expectedSource)){results.push(null);continue;}
              const pixels=await image.evaluate((img,source)=>{
                if(!img.isConnected || (img.currentSrc||img.src)!==source) return null;
                const canvas=document.createElement('canvas');
                const k=Math.min(1,1200/img.naturalWidth,900/img.naturalHeight);
                canvas.width=Math.max(1,Math.floor(k*img.naturalWidth));
                canvas.height=Math.max(1,Math.floor(k*img.naturalHeight));
                try{
                  canvas.getContext('2d').drawImage(img,0,0,canvas.width,canvas.height);
                  return canvas.toDataURL('image/png').split(',')[1];
                }catch{return null;}
              },address);
              if(pixels && pixels.length<=2800000 && bound.url()===pageUrl){results.push(pixels);continue;}
              // Render only this image. A reply screenshot can include the
              // floating composer or another control above the image.
              preview=await image.evaluateHandle((img,src)=>{
                if((!document.hidden && document.hasFocus()) || (img.currentSrc||img.src)!==src ||
                    !/^(?:https:\/\/|blob:|data:image\/)/i.test(src)) return null;
                const scale=Math.min(1,960/img.naturalWidth,720/img.naturalHeight,
                    (innerWidth-24)/img.naturalWidth,(innerHeight-24)/img.naturalHeight);
                if(scale<=0) return null;
                const clone=new Image();
                clone.setAttribute('aria-hidden','true');
                clone.referrerPolicy=img.referrerPolicy;
                if(img.crossOrigin!==null) clone.crossOrigin=img.crossOrigin;
                clone.style.cssText='all:initial!important;position:fixed!important;left:8px!important;top:8px!important;'
                  +'z-index:2147483647!important;pointer-events:none!important;display:block!important;background:white!important;'
                  +'width:'+Math.floor(img.naturalWidth*scale)+'px!important;height:'+Math.floor(img.naturalHeight*scale)+'px!important';
                clone.src=src;
                const active=()=>{if(!document.hidden && document.hasFocus()) clone.dwdDispose();};
                document.addEventListener('visibilitychange',active);
                window.addEventListener('focus',active);
                const timeout=setTimeout(()=>clone.dwdDispose(),4000);
                clone.dwdDispose=()=>{
                  window.removeEventListener('focus',active);
                  document.removeEventListener('visibilitychange',active);
                  clearTimeout(timeout);
                  clone.remove();
                };
                document.documentElement.appendChild(clone);
                return clone;
              },address);
              const clip=await preview.evaluate(async node=>{
                if(!node) return null;
                await Promise.race([node.decode().catch(()=>{}),new Promise(resolve=>setTimeout(resolve,700))]);
                if(!node.isConnected || !node.complete || !node.naturalWidth ||
                  (!document.hidden && document.hasFocus())) return null;
                const rect=node.getBoundingClientRect();
                // A modal or native top layer can still paint above the clone.
                node.style.setProperty('pointer-events','auto','important');
                try{
                  const points=[[rect.left+1,rect.top+1],[rect.right-1,rect.top+1],
                    [rect.left+1,rect.bottom-1],[rect.right-1,rect.bottom-1],
                    [rect.left+rect.width/2,rect.top+rect.height/2]];
                  return points.every(([x,y])=>document.elementFromPoint(x,y)===node) ?
                    {x:rect.left,y:rect.top,width:rect.width,height:rect.height} : null;
                }finally{node.style.setProperty('pointer-events','none','important');}
              });
              if(!clip){results.push(null);continue;}
              const png=await bound.screenshot({clip,type:'png',scale:'css',caret:'initial',timeout:1800});
              const verified=bound.url()===pageUrl && await preview.evaluate(node=>!!node?.isConnected) &&
                await image.evaluate((img,source)=>
                  img.isConnected && img.closest('[id^="model-response-message-content"]')?.id===source[0] &&
                  (img.currentSrc || img.getAttribute('src'))===source[1],
                  ['model-response-message-content'+replyId,address]);
              results.push(verified && png.length<=2*1024*1024 ? png.toString('base64') : null);
            }catch{results.push(null);}
            finally{
              if(preview){
                await preview.evaluate(node=>node?.dwdDispose()).catch(()=>{});
                await preview.dispose().catch(()=>{});
              }
              if(image) await image.dispose().catch(()=>{});
            }
          }
          if(results.length!==images.length || bound.url()!==pageUrl) return null;
          return await bound.evaluate(values=>'DWD_SHARED_JSON_'+btoa(JSON.stringify(values)),results);
        }"""
        try:
            raw = self.reader.tool("browser_run_code_unsafe", {"code": code}).split("### Ran", 1)[0]
            value = decode_extraction(raw)
            return value if isinstance(value, list) and len(value) == len(images) else []
        except (RuntimeError, OSError, ValueError, TypeError, TabNotObservable):
            return []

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
            if(current.chips.length && (!previous || previous.key!==key)) return 'DWD_WAIT';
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

    def reset_direct_composer(self, target, boundary, current_key=None):
        # The scheduler has already reserved this exact target and request. Only
        # the unsent composer is mutable. A live owner of this batch must resume.
        args = json.dumps([boundary, current_key, target])
        result = self.evaluate(target, NATIVE_CLICK_WAIT + GEMINI_NATIVE_CLICK +
            GEMINI_PREVIEW_REMOVE + "const [boundary,currentKey,expectedComposerUrl]=" + args +
            ";return (async()=>{const read=()=>{" + GEMINI_FORM_PROBE + GEMINI_REGISTERED_IMAGE + r"""
                if(!editor || !form || streaming || !nativeClickBoundary(boundary) ||
                    location.origin+location.pathname.replace(/\/$/,'')!==expectedComposerUrl ||
                    [...document.querySelectorAll('[role=dialog],[role=menu],[aria-modal=true]')].some(node=>
                        node.getClientRects().length && !node.closest('[hidden],[aria-hidden=true]'))) return null;
                const scope=editor.closest('input-area-v2,input-area,chat-input') || form;
                if(!scope.contains(editor) || scope.closest('user-query,model-response') ||
                    scope.querySelector('user-query,model-response')) return null;
                const cards=new Set(chips);
                const add=card=>{
                    if(!card || !scope.contains(card) || card.contains(editor)) return false;
                    if([...cards].some(other=>other.contains(card))) return true;
                    for(const other of cards) if(card.contains(other)) cards.delete(other);
                    cards.add(card);
                    return true;
                };
                for(const el of scope.querySelectorAll('uploader-file-preview,.file-preview,.file-preview-container,gem-attachment,.gem-attachment,[data-file-name]')){
                    if(!el.getClientRects().length || el.closest('[hidden],[aria-hidden=true]') || editor.contains(el)) continue;
                    if(!add(el)) return null;
                }
                for(const node of registeredImageCandidates()){
                    if([...cards].some(card=>card.contains(node))) continue;
                    if(!add(registeredImageCard(node) || registeredImageRemoveCard(node))) return null;
                }
                return {editor,scope,chips:[...cards],text:editor.innerText,
                    inputs:[...scope.querySelectorAll('input[type=file]')].filter(node=>node.files?.length)};
            };
            const initial=read();
            if(!initial) return 'DWD_RESET_WAIT';
            const {editor,scope,text}=initial;
            const owner=window.__dailyWorkDeskOwnedDraft;
            if(priorNativeClickPending()){
                const active=window.__dailyWorkDeskNativeClicks.active;
                const previousKey=active.key || (owner?.clicked && owner.key);
                if(!currentKey || !previousKey || previousKey===currentKey || typeof active.stop!=='function')
                    return 'DWD_RESET_WAIT';
                active.stop(); // Never release a persisted claim or discard its confirmed proof.
            }
            if(currentKey && owner?.key===currentKey && !owner.released){
                if(owner.clicked || owner.unownedFileSelection) return 'DWD_RESET_WAIT';
                if(owner.editor===editor) return 'DWD_RESET_RESUME';
            }
            const originalFiles=new Set(initial.inputs.flatMap(input=>[...input.files]));
            const unchanged=s=>s && s.editor===editor && s.scope===scope && s.text===text &&
                window.__dailyWorkDeskOwnedDraft===owner && !priorNativeClickPending() &&
                s.inputs.every(input=>[...input.files].every(file=>originalFiles.has(file)));
            const deadline=performance.now()+3500;
            let current=initial;
            if(!previewRemoveControls(current.chips,scope)) return 'DWD_RESET_WAIT';
            owner?.selectionObserver?.abort();
            owner?.dailyActivation?.abort();
            while(current.chips.length){
                const before=current.chips.slice();
                const button=previewRemoveControls(before,scope)?.[0];
                if(!button?.isConnected || performance.now()>=deadline) return 'DWD_RESET_WAIT';
                button.click();
                do{
                    await new Promise(resolve=>setTimeout(resolve,75));
                    current=read();
                    if(!unchanged(current) || current.chips.some(chip=>!before.includes(chip)) ||
                        performance.now()>=deadline) return 'DWD_RESET_WAIT';
                }while(current.chips.includes(before[0]));
                if(current.chips.length!==before.length-1) return 'DWD_RESET_WAIT';
            }
            if(!unchanged(read())) return 'DWD_RESET_WAIT';
            for(const input of current.inputs){
                if(!input.isConnected || !scope.contains(input)) return 'DWD_RESET_WAIT';
                if(!unchanged(read())) return 'DWD_RESET_WAIT';
                input.value='';
                input.dispatchEvent(new Event('change',{bubbles:true}));
            }
            if(!unchanged(read())) return 'DWD_RESET_WAIT';
            if(text.trim()){
                editor.focus({preventScroll:true});
                if(!unchanged(read())) return 'DWD_RESET_WAIT';
                const sel=window.getSelection(),range=document.createRange();
                range.selectNodeContents(editor);sel.removeAllRanges();sel.addRange(range);
                if(!document.execCommand('delete')) return 'DWD_RESET_WAIT';
            }
            const verified=read();
            if(!verified || verified.editor!==editor || verified.scope!==scope || priorNativeClickPending() ||
                window.__dailyWorkDeskOwnedDraft!==owner || verified.text.trim() || verified.chips.length ||
                verified.inputs.length) return 'DWD_RESET_WAIT';
            const previous=window.__dailyWorkDeskOwnedDraft;
            if(previous){previous.released=true;window.__dailyWorkDeskOwnedDraft=null;}
            return 'DWD_RESET_EMPTY';
        })();""")
        status = result.split('### Ran', 1)[0]
        return '"DWD_RESET_EMPTY"' in status or bool(current_key and '"DWD_RESET_RESUME"' in status)

    def record_not_clicked(self, request, action, *args):
        result = subprocess.run([request["executable"], action, *args], capture_output=True, timeout=8, check=True,
                                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        decision = json.loads(result.stdout.decode("utf-8-sig"))
        if not (decision.get("Released") or decision.get("Recorded")):
            raise RuntimeError("Unused Gemini claim was not released")

    def observe_upload(self, code):
        if self.upload_observation is not None:
            self.upload_observation["Code"] = code

    def registered_preview_issue(self, result, fallback=None):
        match = re.search(r'"DWD_ATTACHMENT_(WAIT|CONFLICT)(?:_([A-Z]+))?"', result)
        if match and match[1] == "WAIT":
            self.observe_upload("attachment-preview-pending")
            reason = {
                "REMOUNT": "图片预览正在重建，等待原附件卡恢复",
                "SOURCE": "图片预览来源变化，等待核对原附件",
            }.get(match[2], "已核对文件输入，图片预览尚未就绪")
            return ATTACHMENT_PREVIEW_WAIT + " · " + reason
        if match or fallback:
            self.observe_upload("draft-conflict")
            reason = {
                "OWNER": "已核对的本批文件交接失效",
                "MULTIPLE": "编辑区出现多个附件，无法唯一核对本轮图片",
                "BASELINE": "预览属于上传前已存在的附件",
                "CARD": "预览与原附件卡无法唯一对应",
                "NAME": "预览文件名与本轮文件不一致",
                "SOURCE": "预览已被另一个文件来源替换",
            }.get(match[2] if match else None)
            return (reason or fallback or "图片预览与本轮文件无法对应") + "。请在绑定原页检查编辑区附件"

    def begin_preparation(self, request, kind, key, attempt=None, page_epoch=None):
        args = [request["workId"], request["target"], kind, key]
        self.progress_request = None
        self.progress_attempt = [attempt] if attempt else []
        self.progress_epoch = page_epoch
        result = subprocess.run([request["executable"], "--gemini-prepare-send", *args, *self.progress_attempt,
                                 *([page_epoch] if attempt and page_epoch else [])],
                                capture_output=True, timeout=8, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        if result.returncode or not json.loads(result.stdout.decode("utf-8-sig")).get("Allowed"):
            return False
        if self.upload_observation is not None:
            self.upload_observation["AttemptId"] = attempt
            self.upload_observation["PageEpoch"] = page_epoch
        self.progress_request = [request["executable"], "--gemini-send-progress", *args]
        self.report_progress("prepare")
        return True

    def report_progress(self, step, attachment=0, attachments=0, page_visibility=None):
        request = getattr(self, "progress_request", None)
        if request is None:
            return
        epoch = getattr(self, "progress_epoch", None)
        details = getattr(self, "progress_attempt", []) + (
            [page_visibility or "-", epoch] if epoch else [page_visibility] if page_visibility else [])
        try:
            subprocess.run(request + [step, str(attachment), str(attachments)] + details,
                           capture_output=True, timeout=3,
                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        except (OSError, subprocess.TimeoutExpired):
            pass  # Status reporting must not interrupt a send already in progress.

    @staticmethod
    def record_native_click(request, kind, key, attempt, native_id, page_epoch=None):
        args = [request["executable"], "--gemini-native-click-receipt", request["workId"],
                kind, key, attempt, native_id]
        if kind == "reply" and page_epoch:
            args.append(page_epoch)
        for retry in range(2):
            try:
                result = subprocess.run(args, capture_output=True, timeout=8,
                                        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
                if not result.returncode:
                    return bool(json.loads(result.stdout.decode("utf-8-sig")).get("Recorded"))
            except subprocess.TimeoutExpired:
                pass
            if retry == 0:
                time.sleep(.2)
        raise RuntimeError("Gemini 原生编号已观察到，工作台回执写入待核对")

    def harvest_native_clicks(self, request, reply):
        if reply is None:
            return False
        proofs = reply.pop("NativeClicks", [])
        if reply.get("Thread") != request["target"] or reply.get("ObservationOnly") or not isinstance(proofs, list):
            return False
        seen = getattr(self.reader, "native_click_recorded", None)
        if seen is None:
            seen = self.reader.native_click_recorded = deque(maxlen=64)
        now = time.monotonic()
        cooldowns = self.reader.native_click_cooldowns = {
            token: deadline for token, deadline in getattr(self.reader, "native_click_cooldowns", {}).items()
            if deadline > now
        }
        visible = {row["Id"] for row in reply["Messages"] if row["Author"] == "用户"}
        waiting = False
        recorded_any = False
        for proof in proofs[:8]:
            if not isinstance(proof, dict) or proof.get("workId") != request["workId"]:
                continue
            kind, key, attempt, native_id = (proof.get(name) for name in ("kind", "key", "attempt", "nativeId"))
            if (kind not in ("direct", "reply") or not isinstance(key, str) or
                not re.fullmatch(r"[A-Za-z0-9:_-]{1,160}", key) or not isinstance(attempt, str) or
                not re.fullmatch(r"[A-Fa-f0-9]{32}", attempt) or not isinstance(native_id, str) or
                not re.fullmatch(r"用户:[A-Fa-f0-9]{8,64}", native_id) or native_id not in visible):
                continue
            token = (request["workId"], request["target"], kind, key, attempt, native_id)
            if token in seen:
                continue
            if token in cooldowns:
                waiting = True
                continue
            try:
                epoch = proof.get("pageEpoch")
                if not isinstance(epoch, str) or epoch != reply.get("PageEpoch"):
                    epoch = None
                recorded = self.record_native_click(request, kind, key, attempt, native_id, epoch)
            except (RuntimeError, OSError, ValueError):
                cooldowns[token] = time.monotonic() + 5
                return True
            recorded_any = recorded_any or recorded
            # A definite refusal means the original claim no longer accepts this receipt.
            # Transport and sharing failures remain eligible on the next poll.
            seen.append(token)
            direct = request.get("direct")
            if (recorded and kind == "direct" and direct and direct["Id"] == key and
                direct.get("Anchor") and not direct.get("QuestionId")):
                direct["ClickNativeId"] = native_id
                self.direct(request, reply)
        if not recorded_any and not current_gemini_send(request):
            # The in-page click ledger is scoped to one epoch and one tab. A reload, a
            # tab switch, or reading the same conversation from the other bound browser
            # leaves the message delivered but its ledger proof invisible. The workbench
            # already persisted the exact sent text and the attempt, so a unique matching
            # user turn is enough to register the click receipt; the workbench still
            # validates text, attachments and anchor order before linking the batch.
            self.recover_native_click_by_content(request, reply)
        return waiting

    @staticmethod
    def recover_native_click_by_content(request, reply):
        pending = request.get("pending")
        if not isinstance(pending, dict):
            return False
        batch = pending.get("BatchId")
        attempt = pending.get("UploadAttemptId")
        epoch = pending.get("UploadAttemptPageEpoch")
        text = pending.get("Text")
        if (not isinstance(batch, str) or not re.fullmatch(r"[0-9a-f]{32}", batch) or
            not isinstance(attempt, str) or not re.fullmatch(r"[A-Fa-f0-9]{32}", attempt) or
            not isinstance(text, str) or not text.strip()):
            return False
        rows = reply.get("Messages") if isinstance(reply, dict) else None
        if not isinstance(rows, list):
            return False

        def normalized(value):
            return re.sub(r"\s+", " ", (value or "").replace("\r", " ")).strip()

        expected = normalized(text)
        lines = [line.strip() for line in text.replace("\r", "").split("\n") if line.strip()]
        signature = normalized(lines[-1]) if lines else ""
        matches = []
        for row in rows:
            if not isinstance(row, dict) or row.get("Author") != "用户":
                continue
            native = row.get("Id")
            if not isinstance(native, str) or not re.fullmatch(r"用户:[A-Fa-f0-9]{8,64}", native):
                continue
            body = normalized(row.get("Text"))
            if ((expected and expected in body) or (len(signature) >= 12 and signature in body)):
                matches.append(native)
        if len(matches) != 1:
            return False
        try:
            return BoundGeminiCommand.record_native_click(request, "reply", batch, attempt, matches[0], epoch)
        except (RuntimeError, OSError, ValueError):
            return False

    def waiting_for_earlier_click(self, target):
        result = self.evaluate(target, NATIVE_CLICK_WAIT +
                               "return priorNativeClickPending() ? 'DWD_EARLIER_CLICK' : 'DWD_NO_EARLIER_CLICK';")
        return '"DWD_EARLIER_CLICK"' in result.split("### Ran", 1)[0]

    @staticmethod
    def attachment_settle_seconds(request):
        value = request.get("attachmentSettleSeconds", 5)
        return value if type(value) is int and 0 <= value <= 15 else 5

    def deliver(self, request, snapshot):
        self.attachment_settle = self.attachment_settle_seconds(request)
        pending = request["pending"]
        if not (self.background and pending.get("RegisteredUpload") and pending.get("Files")):
            return self.deliver_ready(request, snapshot)
        with self.rendered(request["target"]):
            return self.deliver_ready(request, snapshot)

    @contextmanager
    def rendered(self, target, optional=False):
        active = getattr(self, "rendering_target", None)
        if active == target:
            yield
            return
        if active is not None:
            raise BrowserActionError("后台渲染目标正在使用")
        token = uuid4().hex
        try:
            try:
                self.set_background_rendering(target, token, True)
            except (RuntimeError, OSError, ValueError, subprocess.SubprocessError):
                if not optional:
                    raise
                self.reader.rendering_mode = "read-rendering-unavailable"
            self.rendering_target = target
            yield
        finally:
            self.rendering_target = None
            try:
                self.set_background_rendering(target, token, False)
            except (RuntimeError, OSError, ValueError, subprocess.SubprocessError):
                # Delivery claims/receipts remain authoritative if the debug connection closes during cleanup.
                self.reader.rendering_cleanup_failed = True

    def set_background_rendering(self, target, token, enabled):
        # CDP keeps the bound page rendering without raising the Chrome window.
        if getattr(self.reader, "debug_endpoint", False) is None:
            self.reader.initialize()
            code = "async page=>{const [target,token,enabled]=" + json.dumps([target, token, enabled]) + ";" + r"""
                const context=page.context();
                const owners=context.__dailyWorkDeskRenderingPages ||= new Map();
                let bound;
                if(enabled){
                    const matches=context.pages().filter(p=>p.url()===target || p.url()===target+'/');
                    if(matches.length!==1) throw Error('Bound rendering target is not unique');
                    bound=matches[0];
                }else{
                    const owner=owners.get(token);
                    if(!owner) return 'DWD_RENDER_RELEASED';
                    if(owner.target!==target) throw Error('Bound rendering token target changed');
                    bound=owner.page;
                }
                if(typeof bound.dwdSetBoundRendering!=='function') return 'DWD_RENDER_ADAPTER_MISSING';
                if(enabled) owners.set(token,{target,page:bound});
                try{
                    const result=await bound.dwdSetBoundRendering({target,token,enabled});
                    if(result==='DWD_RENDER_UNAVAILABLE') owners.delete(token);
                    return result;
                }finally{if(!enabled) owners.delete(token);}
            }"""
            result = self.reader.tool("browser_run_code_unsafe", {"code": code}).split("### Ran", 1)[0]
            if '"DWD_RENDER_ADAPTER_MISSING"' in result:
                self.reader.rendering_mode = "extension-adapter-pending-reconnect"
            elif '"DWD_RENDER_UNAVAILABLE"' in result:
                self.reader.rendering_mode = "extension-adapter-unavailable"
            elif enabled and '"DWD_RENDER_ENABLED"' in result:
                self.reader.rendering_mode = "extension-emulated"
            elif not enabled and '"DWD_RENDER_RELEASED"' in result:
                self.reader.rendering_cleanup_failed = False
            else:
                raise BrowserActionError("原标签后台渲染状态未确认")
            return
        self.reader.initialize()
        code = "async page=>{const [target,token,enabled]=" + json.dumps([target, token, enabled]) + ";" + r"""
            const pages=page.context().pages();
            if(!enabled){
                for(const bound of pages){
                    const active=bound.__dailyWorkDeskRendering;
                    if(active?.token!==token) continue;
                    try { await active.session.send('Emulation.setFocusEmulationEnabled',{enabled:false}); }
                    finally { delete bound.__dailyWorkDeskRendering; await active.session.detach(); }
                }
                return 'DWD_RENDER_RELEASED';
            }
            const matches=pages.filter(p=>p.url()===target || p.url()===target+'/');
            if(matches.length!==1) throw Error('Bound rendering target is not unique');
            const bound=matches[0];
            if(bound.__dailyWorkDeskRendering) throw Error('Bound rendering is already owned');
            if(await bound.evaluate(()=>document.visibilityState)==='visible') return 'DWD_RENDER_VISIBLE';
            let session;
            try { session=await bound.context().newCDPSession(bound); }
            catch(error) {
                const text=String(error?.message||'');
                // Report capability classes, never arbitrary connector messages or page data.
                if(/closed|disconnect/i.test(text)) return 'DWD_RENDER_DISCONNECTED';
                if(/not supported|unsupported|not implemented|is not a function/i.test(text) ||
                   /Target\.attachToTarget[^\n]*is not allowed: it changes the state of the browser, not of the tab/i.test(text))
                    return 'DWD_RENDER_UNSUPPORTED';
                return 'DWD_RENDER_SESSION_FAILED';
            }
            bound.__dailyWorkDeskRendering={token,session};
            try {
                if(bound.url()!==target && bound.url()!==target+'/') throw Error('Bound rendering target changed');
                await session.send('Emulation.setFocusEmulationEnabled',{enabled:true});
            } catch(error) {
                delete bound.__dailyWorkDeskRendering;
                await session.detach();
                throw error;
            }
            return 'DWD_RENDER_ENABLED';
        }"""
        result = self.reader.tool("browser_run_code_unsafe", {"code": code}).split("### Ran", 1)[0]
        if enabled:
            if '"DWD_RENDER_UNSUPPORTED"' in result:
                # Preview, ownership, upload and native receipt checks still run unchanged.
                self.reader.rendering_mode = "unsupported"
            elif '"DWD_RENDER_ENABLED"' in result:
                self.reader.rendering_mode = "emulated"
            elif '"DWD_RENDER_VISIBLE"' in result:
                self.reader.rendering_mode = "visible"
            else:
                self.reader.rendering_mode = "session-failed"
                raise BrowserActionError("后台渲染连接未建立，请检查原页连接")
        else:
            self.reader.rendering_cleanup_failed = False

    def deliver_ready(self, request, snapshot):
        pending = request["pending"]
        target = request["target"]
        current_only = current_gemini_send(request)
        if not current_only and self.waiting_for_earlier_click(target):
            self.observe_upload("prior-receipt-pending")
            return "等待上一轮 Gemini 原生回执"
        files = pending.get("Files") or []
        self.require_existing_upload_owner = bool(pending.get("UploadResume"))
        key = "reply:" + pending["BatchId"]
        registered = pending.get("RegisteredUpload")
        epoch = snapshot.get("PageEpoch") if registered else None
        self.registered_single_image = bool(self.background and registered and len(files) == 1 and
                                            (mimetypes.guess_type(files[0])[0] or "").startswith("image/"))
        if self.background and registered:
            self.upload_hashes = pending.get("UploadHashes")
            if not isinstance(self.upload_hashes, list) or len(self.upload_hashes) != len(files):
                self.observe_upload("staged-attachment-invalid")
                return "本机暂存附件缺少内容核验记录，等待核对原件"
        anchor = delivery_boundary(snapshot)
        if not anchor:
            self.observe_upload("bound-history-unreadable")
            return "等待核对原页最近一条提问"
        if current_only:
            if not self.begin_preparation(request, "reply", pending["BatchId"]):
                self.observe_upload("prior-receipt-pending")
                return "等待已开始准备的 Gemini 消息投递完成"
            if not self.reset_direct_composer(target, (anchor, snapshot.get("PageEpoch")), key):
                self.observe_upload("composer-not-ready")
                return "未确认本轮输入区就绪，未发送"
        attempt = uuid4().hex
        stale_draft = False
        if self.registered_single_image:
            path = Path(files[0])
            if not path.is_file():
                self.observe_upload("staged-attachment-invalid")
                return "本机暂存的图片已不可读，等待核对原附件"
            if path.stat().st_size > 50 * 1024 * 1024:
                self.observe_upload("unsupported-attachment")
                return "后台投递单批附件超过 50 MB"
            checked, previous_attempt, stale_draft = self.registered_image_preflight(target, key, path, (anchor, epoch))
            if checked:
                return checked
            if not previous_attempt and not stale_draft:
                self.observe_upload("composer-not-ready")
                self.apply_model(target, request.get("selection"))
                checked, previous_attempt, stale_draft = self.registered_image_preflight(target, key, path, (anchor, epoch))
                if checked:
                    return checked
            last_attempt = pending.get("UploadAttemptId")
            same_epoch = pending.get("UploadAttemptPageEpoch") == epoch
            outcome = pending.get("UploadAttemptOutcome")
            resume = pending.get("UploadResume")
            resuming = bool(resume and not resume.get("StartedAttemptId"))
            resume_mode = registered_resume_mode(
                resume, last_attempt=last_attempt, attempt_epoch=pending.get("UploadAttemptPageEpoch"),
                page_epoch=epoch, previous_attempt=previous_attempt, stale_draft=stale_draft)
            if resume_mode == "blocked":
                self.observe_upload("draft-conflict")
                return "恢复授权与原页或附件归属不一致，保留原页且不重新上传"
            if resume_mode == "restage":
                # Both preflights observed a clean composer. A fresh owner can
                # be created only after the server records the resumed attempt.
                self.require_existing_upload_owner = False
            if previous_attempt:
                if not same_epoch or previous_attempt != last_attempt or (outcome not in (None, "retry") and not resuming):
                    self.observe_upload("draft-conflict")
                    return "原页编辑区仍有上次投递附件，当前批次未获准接续该草稿"
                if outcome == "retry" or resuming:
                    self.retry_upload_from = previous_attempt
                else:
                    attempt = previous_attempt
            elif last_attempt and same_epoch and outcome is None:
                attempt = last_attempt
        if current_only and stale_draft:
            self.observe_upload("draft-conflict")
            return "本轮清空后输入区又有变化，未发送"
        if stale_draft and (request.get("recentUnverifiedReturn") or request.get("recentUnverifiedDirect") or
                            not snapshot.get("ReceiptHistorySafe")):
            self.observe_upload("prior-receipt-pending")
            return "等待核对上一轮 Gemini 原生回执后再清理旧草稿"
        started = (self.begin_preparation(request, "reply", pending["BatchId"], attempt, epoch) if registered else
                   current_only or self.begin_preparation(request, "reply", pending["BatchId"]))
        if not started:
            self.observe_upload("prior-receipt-pending")
            return "等待已开始准备的 Gemini 消息投递完成"
        if stale_draft:
            status = self.clear_registered_image_stale_draft(target, path, (anchor, epoch),
                                                             request.get("protectedDraftTexts") or [],
                                                             request.get("disposableImageDrafts") or {})
            if status:
                return status
            self.apply_model(target, request.get("selection"))
            checked, previous_attempt, stale_draft = self.registered_image_preflight(target, key, path, (anchor, epoch))
            if checked:
                return checked
            if previous_attempt or stale_draft:
                self.observe_upload("draft-conflict")
                return "清理后原页编辑区再度变化，等待核对"
        if not current_only and not self.background and not ((files and self.has_pending_upload(target, key)) or
                                        self.has_prepared_draft(target, key, pending["Text"])):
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
        def claim_prepared(flags):
            args = [request["executable"], "--gemini-sidecar-claim", request["workId"], pending["BatchId"], claim_boundary(anchor, attempt)]
            args.extend((flags or "-", attempt))
            if epoch:
                args.append(epoch)
            claim = subprocess.run(args, capture_output=True, timeout=8,
                                   creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            return not claim.returncode and json.loads(claim.stdout.decode("utf-8-sig")).get("Text") == pending["Text"]

        def record_not_clicked():
            action = "--gemini-sidecar-upload-not-clicked" if registered else "--gemini-sidecar-not-clicked"
            self.record_not_clicked(request, action, request["workId"], pending["BatchId"], attempt)
            self.observe_upload("not-clicked")
            return "未点击发送，等待工作台按原批次重试" if registered else "未点击发送，等待重新核对网页"

        if not self.background:
            self.apply_model(target, request.get("selection"))
        return self.send_checked(target, key, pending["Text"],
                                 files, request["executable"], claim_prepared, replace_text=not current_only and not self.background,
                                 not_clicked=record_not_clicked, settings=request.get("selection"),
                                 history_boundary=(anchor, snapshot.get("PageEpoch")),
                                 receipt_claim={"kind":"reply", "key":pending["BatchId"],
                                                "attempt":attempt, "workId":request["workId"]})

    def registered_image_preflight(self, target, key, path, boundary):
        args = json.dumps([key, path.name, mimetypes.guess_type(path.name)[0], *boundary])
        result = self.evaluate(target, GEMINI_FORM_PROBE + NATIVE_CLICK_WAIT + GEMINI_NATIVE_CLICK +
            GEMINI_REGISTERED_IMAGE + "const [key,name,mime,anchor,epoch]=" + args + ";" + r"""
            if(!editor) return editors.length > 1 ? 'DWD_COMPOSER_AMBIGUOUS' : 'DWD_COMPOSER_MISSING';
            if(!form) return 'DWD_COMPOSER_FORM_MISSING';
            if(streaming) return 'DWD_COMPOSER_STREAMING';
            if([...document.querySelectorAll('[role=dialog],[role=menu],[aria-modal=true]')]
                .some(node=>node.getClientRects().length && !node.closest('[hidden],[aria-hidden=true]')))
                return 'DWD_COMPOSER_OVERLAY';
            if(!nativeClickBoundary([anchor,epoch])) return 'DWD_BOUNDARY_CHANGED';
            if(priorNativeClickPending()) return 'DWD_EARLIER_CLICK';
            const draft=window.__dailyWorkDeskOwnedDraft;
            if(draft?.key===key && draft.unownedFileSelection) return 'DWD_MANUAL_DRAFT';
            if(draft?.key===key && draft.registeredSingleImage && !draft.clicked && !draft.released &&
                draft.editor===editor && draft.form===form && draft.epoch===epoch && draft.verifiedFileHandoff &&
                /^[a-f0-9]{32}$/.test(draft.attempt))
                return 'DWD_RESUME_'+draft.attempt+'_END';
            if(editor.innerText.trim() || chips.length || registeredImageCandidates().length ||
                [...form.querySelectorAll('input[type=file]')].some(input=>input.files?.length)){
                if(draft?.key===key) return 'DWD_MANUAL_DRAFT';
                return registeredImageInputs(mime,name,true).length===1 ? 'DWD_STALE_DRAFT' : 'DWD_MANUAL_DRAFT';
            }
            if(registeredImageInputs(mime,name).length===1) return 'DWD_READY';
            // A clean, refreshed Gemini composer creates its file input lazily from the upload menu.
            return !document.querySelector('input[type=file]') && registeredImageUploadToggle() ?
                'DWD_READY' : 'DWD_INPUT_UNAVAILABLE';""").split('### Ran', 1)[0]
        if '"DWD_STALE_DRAFT"' in result:
            return None, None, True
        resume = re.search(r'"DWD_RESUME_([a-f0-9]{32})_END"', result)
        if resume or '"DWD_READY"' in result:
            return None, resume.group(1) if resume else None, False
        for marker, code, message in (
                ("DWD_COMPOSER_AMBIGUOUS", "composer-not-ready", "原页可见编辑区不唯一，未选择附件"),
                ("DWD_COMPOSER_MISSING", "composer-not-ready", "原页未找到可用编辑区，未选择附件"),
                ("DWD_COMPOSER_FORM_MISSING", "composer-not-ready", "编辑区已出现，未定位所属发送表单"),
                ("DWD_COMPOSER_STREAMING", "composer-not-ready", "Gemini 仍在生成，等待结束后再选附件"),
                ("DWD_COMPOSER_OVERLAY", "composer-not-ready", "原页有可见菜单或对话框，未选择附件"),
                ("DWD_BOUNDARY_CHANGED", "page-changed", "发送前 Gemini 原页或原生历史锚点变化，等待核对"),
                ("DWD_EARLIER_CLICK", "prior-receipt-pending", "等待上一轮 Gemini 原生回执"),
                ("DWD_MANUAL_DRAFT", "draft-conflict", "原页已有人工草稿或附件，保留原内容"),
                ("DWD_INPUT_UNAVAILABLE", "attachment-input-unavailable", "原页未找到唯一可用的图片文件输入控件")):
            if '"' + marker + '"' in result:
                self.observe_upload(code)
                return message, None, False
        self.observe_upload("composer-not-ready")
        return "原页后台编辑器尚未就绪，等待核对输入区", None, False

    def clear_registered_image_stale_draft(self, target, path, boundary, protected_texts, disposable_drafts):
        args = json.dumps([path.name, mimetypes.guess_type(path.name)[0], boundary, protected_texts, disposable_drafts])
        result = self.evaluate(target, NATIVE_CLICK_WAIT + GEMINI_NATIVE_CLICK + GEMINI_PREVIEW_REMOVE +
            GEMINI_DRAFT_MATCH + "const [name,mime,boundary,protectedTexts,disposableDrafts]=" + args + ";" +
            "return (async()=>{const read=()=>{" + GEMINI_FORM_PROBE + GEMINI_REGISTERED_IMAGE + r"""
                if(!editor || !form || streaming || !nativeClickBoundary(boundary) || priorNativeClickPending() ||
                    [...document.querySelectorAll('[role=dialog],[role=menu],[aria-modal=true]')].some(node=>
                        node.getClientRects().length && !node.closest('[hidden],[aria-hidden=true]'))) return null;
                const cards=new Set(chips);
                for(const node of registeredImageCandidates()){
                    if([...cards].some(card=>card.contains(node))) continue;
                    const card=registeredImageCard(node) || registeredImageRemoveCard(node);
                    if(!card) return null;
                    cards.add(card);
                }
                const owner=window.__dailyWorkDeskOwnedDraft;
                const file=owner?.verifiedFileHandoff?.file;
                const ownsPreview=!!file && (!owner.clicked || !!owner.registeredImage) &&
                    registeredImagePreview({...owner,clicked:false},owner.key,file.name)==='DWD_ATTACHMENT_VERIFIED';
                return {editor,form,cards,ownsPreview,inputs:[...form.querySelectorAll('input[type=file]')].filter(n=>n.files?.length),
                    compatible:registeredImageInputs(mime,name,true),text:editor.innerText};
            };
            let state=read();
            if(!state || state.compatible.length!==1) return 'DWD_CLEAR_WAIT';
            const {editor,form,text}=state;
            const owner=window.__dailyWorkDeskOwnedDraft;
            const handoff=owner?.verifiedFileHandoff;
            const ownsInputs=current=>current.inputs.every(input=>input===handoff?.input &&
                input.files.length===1 && input.files[0]===handoff.file);
            const clearOwnedInput=operation=>{
                const before=owner.backgroundSelection;
                owner.backgroundSelection={input:handoff.input,files:[]};
                try { operation(); }
                finally { owner.backgroundSelection=before; }
            };
            const disposable=owner?.registeredSingleImage && handoff && disposableDrafts[owner.key]===owner.attempt &&
                !owner.unownedFileSelection && owner.editor===editor && owner.form===form && owner.epoch===boundary[1] &&
                !text.trim() && state.cards.size<=1 && (!state.cards.size || state.ownsPreview) && ownsInputs(state);
            if(text.trim() && protectedTexts.some(t=>t.trim() &&
                (draftMatches(editor,t.trim()) || text.trim()===t.trim())))
                return 'DWD_CLEAR_RECEIPT';
            // A draft with unknown attachment ownership is always preserved.
            // An unrelated historical claim does not prove this draft belongs to it.
            if(!disposable) return 'DWD_CLEAR_UNOWNED';
            if([...state.inputs].some(input=>input!==state.compatible[0]) ||
                !previewRemoveControls([...state.cards],form)) return 'DWD_CLEAR_WAIT';
            const deadline=performance.now()+3000;
            const unchanged=current=>current && current.editor===editor && current.form===form && current.text===text &&
                window.__dailyWorkDeskOwnedDraft===owner && !owner.unownedFileSelection && ownsInputs(current);
            while(state.cards.size){
                const before=state.cards;
                const card=[...before][0], button=previewRemoveControls([card],form)?.[0];
                const current=read();
                if(!button?.isConnected || performance.now()>=deadline || !unchanged(current) || !current.ownsPreview ||
                    current.cards.size!==1 || !current.cards.has(card) || previewRemoveControls([card],form)?.[0]!==button)
                    return 'DWD_CLEAR_WAIT';
                clearOwnedInput(()=>button.click());
                do {
                    await new Promise(resolve=>setTimeout(resolve,75));
                    state=read();
                    if(!unchanged(state) || [...state.cards].some(n=>!before.has(n)) || performance.now()>=deadline)
                        return 'DWD_CLEAR_WAIT';
                } while(state.cards.has(card));
                if(state.cards.size!==before.size-1) return 'DWD_CLEAR_WAIT';
            }
            if(state.inputs.length){
                const current=read(), input=handoff.input;
                if(!unchanged(current) || current.cards.size || current.inputs.length!==1 ||
                    current.inputs[0]!==input || current.compatible[0]!==input) return 'DWD_CLEAR_WAIT';
                clearOwnedInput(()=>{
                    input.value='';
                    input.dispatchEvent(new Event('input',{bubbles:true,composed:true}));
                    if(!input.files.length && !owner.unownedFileSelection)
                        input.dispatchEvent(new Event('change',{bubbles:true,composed:true}));
                });
                state=read();
            }
            if(!unchanged(state) || state.cards.size || state.inputs.length) return 'DWD_CLEAR_WAIT';
            state=read();
            if(!state || state.editor!==editor || state.form!==form || state.text.trim() || state.cards.size || state.inputs.length)
                return 'DWD_CLEAR_WAIT';
            return 'DWD_CLEARED';
        })();""").split('### Ran', 1)[0]
        if '"DWD_CLEARED"' in result:
            return None
        if '"DWD_CLEAR_RECEIPT"' in result:
            self.observe_upload("prior-receipt-pending")
            return "编辑区内容可能属于待核对的发送，等待原生回执核对"
        if '"DWD_CLEAR_UNOWNED"' in result:
            self.observe_upload("draft-conflict")
            return "无法确认原页草稿归属。请在绑定 Gemini 原页核对编辑区，移除确认不再需要的附件后重新发起"
        self.observe_upload("draft-conflict")
        return "原页草稿或附件控件发生变化，无法确认已清空"

    def direct(self, request, reply):
        self.attachment_settle = self.attachment_settle_seconds(request)
        ticket = request["direct"]
        target = request["target"]
        prompts = [row for row in reply["Messages"] if row["Author"] == "用户"]
        ids = [row["Id"] for row in prompts]
        anchor = ticket["Anchor"]
        files = ticket["Attachments"]
        names = sorted(f["Name"] for f in files)
        def attachments_match(row):
            shown = sorted(row.get("AttachmentNames") or [])
            image_count = row.get("ImageCount", 0)
            flags = ticket.get("PreviewImageFlags") or ""
            verified = len(flags) == len(files) and all(flag in "01" for flag in flags)
            if not image_count:
                return receipt_file_names_match(names, shown, verified)
            return (verified and flags.count("1") == image_count and receipt_file_names_match(
                    [f["Name"] for f, flag in zip(files, flags) if flag == "0"], shown, True))
        if direct_has_claim(ticket):
            question = ticket.get("QuestionId")
            native_id = ticket.get("ClickNativeId")
            if question is None and native_id and native_id != anchor:
                visible = prompts[ids.index(anchor) + 1:] if anchor in ids else prompts
                matches = [r for r in visible if r["Id"] == native_id]
                if len(matches) == 1 and attachments_match(matches[0]):
                    question = native_id
            if question and question in ids:
                reply["DirectQuestion"] = question
                answers = [r for r in reply["Messages"] if r["Author"] == "Gemini" and r.get("QuestionId") == question]
                if len(answers) == 1:
                    reply["DirectAnswer"] = answers[0].get("Markdown") or answers[0]["Text"]
                    reply["DirectAnswerId"] = answers[0]["Id"]
                return "已核对本轮原页消息"
            return "等待核对本轮原页消息"
        if expired_direct_receipt_only(request):
            return "请求已过期，仅核对原页回执"
        current_only = current_gemini_send(request)
        boundary = delivery_boundary(reply)
        replace_text = ticket.get("ReplaceDraftText") is True
        if reply["State"] != "已同步" or not boundary:
            return "等待原页空闲"
        if not current_only and self.waiting_for_earlier_click(target):
            return "等待上一轮 Gemini 原生回执"
        key = "direct:" + ticket["Id"]
        if not self.begin_preparation(request, "direct", ticket["Id"]):
            return "当前请求尚未取得准备顺序，等待 Gemini 队列"
        resume_upload = False
        if not current_only:
            resume_upload = bool((files and self.has_pending_upload(target, key)) or self.has_prepared_draft(target, key, ticket["Text"]))
        if not current_only and not replace_text and not resume_upload:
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
                args = [request["executable"], "--gemini-direct-claim", ticket["Id"], claim_boundary(boundary, attempt),
                        flags or "-", attempt]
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
                if current_only or replace_text:
                    check = subprocess.run([request["executable"], "--gemini-direct-replace-draft", ticket["Id"]],
                                           capture_output=True, timeout=8,
                                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
                    if check.returncode or not json.loads(check.stdout.decode("utf-8-sig")).get("Allowed"):
                        return "本轮已过期、已领取或有更新的用户消息，重新核对队列"
                    if current_only:
                        if not upload_attempt and not self.reset_direct_composer(target, (boundary, reply.get("PageEpoch")), key):
                            return "未确认本轮输入区就绪，未发送"
                    elif not resume_upload and not self.reset_direct_composer(target, (boundary, reply.get("PageEpoch"))):
                        return "未确认输入框与附件栏已清空，未发送"
                try:
                    return self.send_checked(target, key, ticket["Text"], paths,
                                             request["executable"], claim_prepared, replace_text and not current_only,
                                             not_clicked=record_not_clicked,
                                             settings=request.get("selection"), retrying=bool(upload_attempt),
                                             history_boundary=(boundary, reply.get("PageEpoch")),
                                             receipt_claim={"kind":"direct", "key":ticket["Id"],
                                                            "attempt":attempt, "workId":request["workId"]})
                except AttachmentUploadError as exc:
                    # This error is emitted before a send claim or a click. Recheck the live page and
                    # the queue, including replacement permission, before another attempt can upload.
                    if upload_attempt or not exc.retryable or not replace_text:
                        raise
                    time.sleep(.5)
                    current = self.composer_snapshot(target) if reply.get("ComposerOnly") else snapshot(self, "Gemini", target)
                    if (current["State"] != "已同步" or current.get("PageEpoch") != reply.get("PageEpoch") or
                            [r for r in current["Messages"] if r["Author"] == "用户"] != prompts):
                        return "附件上传失败，未点击发送；原页有变化，等待重新核对"

    def upload_attachments(self, target, files, executable, replace_text=False, key=None):
        daily = self.background or (is_default_chrome(self.reader.profile) and
                                    not getattr(self.reader, "debug_endpoint", None))
        document_batch = len(files) > 1 and any(
            not (mimetypes.guess_type(file)[0] or "").startswith("image/") for file in files)
        # The extension can acknowledge a bulk FileList before Gemini's document picker renders it.
        # Verify each file in the same draft before handing off the next document.
        if daily and document_batch and key:
            self.upload_daily_files(target, files, replace_text, key, executable)
            return
        if self.upload_through_native_input(target, files, key):
            return
        if self.registered_single_image:
            try:
                if self.initialize_registered_image_input(target, key):
                    if self.upload_through_native_input(target, files, key):
                        return
            finally:
                self.finish_registered_image_menu(target, key)
            self.observe_upload("attachment-input-unavailable")
            raise AttachmentUploadError("原页未找到唯一可用的图片文件输入控件", retryable=False)
        if daily:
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

    def initialize_registered_image_input(self, target, key):
        args = json.dumps(key)
        result = self.evaluate(target, GEMINI_FORM + GEMINI_NATIVE_CLICK + GEMINI_REGISTERED_IMAGE + "const key=" + args + ";" + r"""
            return (async()=>{
                const own=window.__dailyWorkDeskOwnedDraft;
                const unchanged=()=>window.__dailyWorkDeskOwnedDraft===own && own?.key===key &&
                    own.registeredSingleImage && own.form===form && own.editor===editor &&
                    form.isConnected && editor.isConnected && !own.clicked && !own.released &&
                    !own.unownedFileSelection && !own.verifiedFileHandoff && own.selectedFiles===null &&
                    editor.innerText===own.initialText && !editor.innerText.trim() && !geminiIsGenerating() &&
                    Array.isArray(own.historyBoundary) && nativeClickBoundary(own.historyBoundary);
                if(!unchanged() || window.__dailyWorkDeskUploadInitialization || chips.length || registeredImageCandidates().length ||
                    document.querySelector('input[type=file]') ||
                    [...form.querySelectorAll('[role=progressbar],[aria-busy=true],[data-upload-state=uploading]')]
                        .some(n=>n.getClientRects().length && !n.closest('[hidden],[aria-hidden=true]')) ||
                    [...document.querySelectorAll('[role=dialog],[role=menu],[aria-modal=true]')]
                        .some(n=>n.getClientRects().length && !n.closest('[hidden],[aria-hidden=true]')))
                    return 'DWD_INPUT_INIT_UNAVAILABLE';
                const button=registeredImageUploadToggle();
                if(!button || button.getAttribute('aria-expanded')==='true') return 'DWD_INPUT_INIT_UNAVAILABLE';
                const observer=new AbortController();
                const menu={button,observer,interrupted:false};
                own.uploadInitialization=menu;
                window.__dailyWorkDeskUploadInitialization={key,own,menu};
                for(const type of ['pointerdown','keydown','input','change','paste','drop'])
                    document.addEventListener(type,e=>{if(e.isTrusted) menu.interrupted=true;},
                        {capture:true,signal:observer.signal});
                button.click();
                for(let i=0;i<12;i++){
                    if(!unchanged() || menu.interrupted) return 'DWD_INPUT_INIT_CHANGED';
                    if(form.querySelector('input[type=file]')) return 'DWD_INPUT_INITIALIZED';
                    await new Promise(done=>setTimeout(done,100));
                }
                return 'DWD_INPUT_INIT_UNAVAILABLE';
            })();""").split('### Ran', 1)[0]
        ready = '"DWD_INPUT_INITIALIZED"' in result
        return ready

    def finish_registered_image_menu(self, target, key):
        self.evaluate(target, GEMINI_FORM_PROBE + "const key=" + json.dumps(key) + ";" + r"""
            const entry=window.__dailyWorkDeskUploadInitialization;
            if(entry?.key!==key) return;
            const {own,menu}=entry;
            try {
                if(editor && form && window.__dailyWorkDeskOwnedDraft===own && !menu.interrupted && !own.unownedFileSelection && own.editor===editor && own.form===form &&
                    !own.clicked && !own.released && editor.innerText===own.initialText &&
                    menu.button.isConnected && menu.button.getAttribute('aria-expanded')==='true')
                    menu.button.click();
            } finally {
                menu.observer.abort();delete own.uploadInitialization;
                if(window.__dailyWorkDeskUploadInitialization===entry) delete window.__dailyWorkDeskUploadInitialization;
            }
        """)

    def upload_through_native_input(self, target, files, key):
        """Use the composer's native control when it can be identified without a picker."""
        paths = [Path(file) for file in files]
        if sum(path.stat().st_size for path in paths) > 50 * 1024 * 1024:
            return False  # Keep the browser-native path handoff for large files.
        types = [[path.name, mimetypes.guess_type(path.name)[0] or "application/octet-stream"] for path in paths]
        setup = GEMINI_FORM + GEMINI_REGISTERED_IMAGE + "const args=" + json.dumps({"key": key, "types": types}) + ";" + r"""
            const draft=window.__dailyWorkDeskOwnedDraft;
            if(!draft || draft.key!==args.key || draft.editor!==editor || !editor?.isConnected ||
               draft.clicked || draft.released || draft.unownedFileSelection || draft.text!==null || streaming ||
               draft.uploadInitialization?.interrupted ||
               editor.innerText!==draft.initialText)
                return 'DWD_DRAFT_CHANGED';
            if(draft.registeredSingleImage && (draft.form!==form || draft.epoch!==String(performance.timeOrigin)))
                return 'DWD_DRAFT_CHANGED';
            if(draft.selectedFiles?.length===args.types.length) return 'DWD_SELECTED';
            if(chips.length || draft.selectedFiles!==null) return 'DWD_NO_DIRECT';
            if(draft.registeredSingleImage && registeredImageCandidates().length) return 'DWD_DRAFT_CHANGED';
            const candidates=draft.registeredSingleImage ? registeredImageInputs(args.types[0][1],args.types[0][0]) :
                [...form.querySelectorAll('input[type=file]')].filter(input=>{
                if(input.disabled || input.webkitdirectory || input.files?.length ||
                   (args.types.length>1 && !input.multiple)) return false;
                const accepts=input.accept.toLowerCase().split(',').map(value=>value.trim()).filter(Boolean);
                return args.types.every(([name,type])=>{
                    if(!type.startsWith('image/') && input.closest('images-files-uploader')) return false;
                    if(!accepts.length) return true;
                    const extension=name.includes('.') ? '.'+name.split('.').pop().toLowerCase() : '';
                    return accepts.includes(extension) || accepts.includes(type) || accepts.includes(type.split('/')[0]+'/*');
                });
            });
            if(candidates.length!==1) return 'DWD_NO_DIRECT';
            const input=candidates[0];"""
        self.observe_upload("connection-unavailable")
        status = self.evaluate(target, setup + "return 'DWD_DIRECT';").split("### Ran", 1)[0]
        if '"DWD_NO_DIRECT"' in status:
            return False
        if '"DWD_SELECTED"' in status:
            return True
        if '"DWD_DIRECT"' not in status:
            self.observe_upload("draft-conflict")
            raise AttachmentUploadError("直接选择附件前草稿状态已变化", retryable=False)
        payload = self.browser_file_payload(paths)
        self.report_progress("file", 1, len(paths))
        selected = self.evaluate(target, setup + "const content=" + json.dumps(payload) + ";" + r"""
            const files=new DataTransfer();
            for(const [i,[name,type]] of args.types.entries()){
                const bytes=Uint8Array.from(atob(content[i]),char=>char.charCodeAt(0));
                files.items.add(new File([bytes],name,{type}));
            }
            if(draft.background) return draft.acceptProgrammaticFiles(input,files.files) ?
                'DWD_SELECTED' : 'DWD_DIRECT_UNCONFIRMED';
            input.files=files.files;
            if(input.files.length!==files.files.length || [...input.files].some((file,index)=>
                file.name!==files.files[index].name || file.size!==files.files[index].size))
                return 'DWD_DIRECT_UNCONFIRMED';
            input.dispatchEvent(new Event('input',{bubbles:true,composed:true}));
            input.dispatchEvent(new Event('change',{bubbles:true,composed:true}));
            return draft.selectedFiles?.length===args.types.length ? 'DWD_SELECTED' :
                'DWD_DIRECT_UNCONFIRMED';""").split("### Ran", 1)[0]
        if '"DWD_SELECTED"' not in selected:
            self.observe_upload("attachment-selection-unconfirmed")
            raise AttachmentUploadError("直接选择附件后无法核实文件选择，本轮保留核对", retryable=False)
        self.report_progress("file-selected", len(paths), len(paths))
        return True

    def browser_file_payload(self, paths):
        try:
            contents = [path.read_bytes() for path in paths]
        except OSError as exc:
            self.observe_upload("staged-attachment-invalid")
            raise AttachmentUploadError("暂存附件无法读取，等待核对本机文件", retryable=False) from exc
        if self.upload_hashes is not None:
            hashes = [base64.b64encode(sha256(content).digest()).decode("ascii") for content in contents]
            if self.upload_hashes != hashes:
                self.observe_upload("staged-attachment-invalid")
                raise AttachmentUploadError("暂存附件内容已变化，等待核对原件", retryable=False)
        return [base64.b64encode(content).decode("ascii") for content in contents]

    def upload_daily_files(self, target, files, replace_text, key=None, executable=None):
        # A Chrome extension cannot grant local path access to its debugger.
        # Supply only this round's registered file bytes to the verified page input.
        paths = [Path(file) for file in files]
        if sum(path.stat().st_size for path in paths) > 50 * 1024 * 1024:
            route = "后台投递" if self.background else "日常 Chrome"
            raise AttachmentUploadError(route + "单批附件超过 50 MB", retryable=False)
        payload = [[path.name, mimetypes.guess_type(path)[0] or "application/octet-stream", content]
                   for path, content in zip(paths, self.browser_file_payload(paths))]
        if key:
            prefix = self.verified_daily_attachment_prefix(target, key, paths)
            while 0 <= prefix < len(paths):
                handoff = self.select_one_daily_file(target, key, prefix, paths[prefix], payload[prefix], len(paths), executable)
                self.report_progress("preview", prefix + 1, len(paths))
                for _ in range(16):
                    verified = self.verified_daily_attachment_prefix(target, key, paths)
                    if verified == prefix + 1:
                        break
                    time.sleep(.15)
                else:
                    detail = "网页拖放已触发，等待实际附件卡片" if handoff == "drop" else "文件输入已核对，等待实际附件卡片"
                    raise AttachmentPreviewPending(detail)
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
        is_document = not payload[1].startswith("image/")
        def recover_handoff(reason):
            guarded = self.evaluate(target, "const arg=" + args + ";" + ownership + """
                if(!valid) return 'DWD_DRAFT_CHANGED';
                own.dailyChooserAttempt=arg.nonce;
                own.dailyChooserInput=null;
                return 'DWD_READY';""")
            if '"DWD_READY"' not in guarded.split("### Ran", 1)[0]:
                raise AttachmentUploadError(stage + reason + "，请核对当前草稿；已选附件保留", retryable=False)
            self.report_progress("drop", index + 1, total)
            return self.drop_one_daily_file(target, key, index, nonce, payload, stage + reason, total=total)

        if self.background:
            return recover_handoff("后台文件输入或网页附件区")
        if getattr(self, "daily_upload_after_recovery", False) and not is_document:
            return recover_handoff("重连后交接附件")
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
            return recover_handoff("菜单中无唯一上传项，核对原生文件输入或附件区")
        self.report_progress("picker", index + 1, total)
        # Chrome's document picker needs a browser pointer activation. A DOM
        # click can return successfully without ever opening the file chooser.
        use_pointer = is_document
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
                    const observed = new Set();
                    own.dailyActivatedInputs=observed;
                    const activation = new AbortController();
                    own.dailyActivation?.abort();
                    own.dailyActivation=activation;
                    // An extension can miss the chooser event even when the menu invokes an input.
                    document.addEventListener('click',event=>{
                        const input=event.target;
                        if(window.__dailyWorkDeskOwnedDraft===own && own.dailyChooserAttempt===arg.nonce &&
                            input instanceof HTMLInputElement && input.type==='file' && !input.disabled &&
                            !input.webkitdirectory && (!arg.documentUpload || !input.closest('images-files-uploader')))
                            observed.add(input);
                    },{capture:true,signal:activation.signal});
                    return items[0];
                },{...arg,documentUpload:usePointer});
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
                    clicked=error.name==='TimeoutError' ? 'DWD_CLICK_TIMEOUT' : 'DWD_CLICK_FAILED';
                }
                const captured=clicked==='DWD_CLICKED' && await capture;
                const activated=await page.evaluate(arg=>{""" + ownership + """
                    if(!own || own.dailyChooserAttempt!==arg.nonce) return false;
                    own.dailyActivation?.abort();
                    const inputs=own.dailyActivatedInputs;
                    own.dailyActivatedInputs=null;
                    if(!valid || !inputs || inputs.size!==1) return false;
                    const input=[...inputs][0];
                    if(!input.isConnected || input.ownerDocument!==document || input.disabled || input.files?.length ||
                        own.dailyChooserInput && own.dailyChooserInput!==input) return false;
                    own.dailyChooserInput=input;
                    return true;
                },arg);
                if(clicked!=='DWD_CLICKED') return clicked;
                return captured ? 'DWD_CAPTURED' : activated ? 'DWD_INPUT_OBSERVED' : 'DWD_NO_INPUT';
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
                self.report_progress("picker-unconfirmed", index + 1, total)
                self.report_progress("drop", index + 1, total)
                return self.drop_one_daily_file(target, key, index, nonce, payload, stage + detail, total=total)
            raise AttachmentUploadError(stage + detail, retryable=False)
        observed_input = '"DWD_INPUT_OBSERVED"' in front
        if not modal and '"DWD_CAPTURED"' not in front and not observed_input:
            raise AttachmentUploadError(stage + "上传操作没有返回可识别状态", retryable=False)
        self.report_progress("picker-input-observed" if observed_input else "picker-confirmed", index + 1, total)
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
                if(!own.recordDailySelection(input)) return 'DWD_CHANGED';
                input.dispatchEvent(new Event('input',{bubbles:true,composed:true}));
                input.dispatchEvent(new Event('change',{bubbles:true,composed:true}));
                return own.selectedFiles?.length===arg.index+1 && own.selectedFiles[arg.index]===name ?
                    'DWD_SELECTED' : 'DWD_WAIT_SELECTION';
            })();""")
        selection = self.evaluate(target, select).split("### Ran", 1)[0]
        if '"DWD_SELECTED"' not in selection:
            if '"DWD_CHANGED"' in selection:
                raise AttachmentUploadError(stage + "文件控件或草稿已变化，保留原页待核对", retryable=False)
            raise AttachmentPreviewPending(stage + "文件选择回执尚未确认，保留本轮草稿并核对附件卡片")
        self.report_progress("file-selected", index + 1, total)
        return "input"

    def drop_one_daily_file(self, target, key, index, nonce, payload, picker_failure, use_input=True, total=0):
        args = json.dumps({"key": key, "index": index, "nonce": nonce, "file": payload, "useInput": use_input,
                           "background": self.background})
        code = GEMINI_FORM + GEMINI_UPLOAD_MENU_ITEMS + "const args=" + args + ";" + """
            const own=window.__dailyWorkDeskOwnedDraft;
            const index=args.index;
            const selected=own?.selectedFiles;
            if(!own || own.key!==args.key || own.dailyChooserAttempt!==args.nonce ||
                own.editor!==editor || !editor.isConnected || own.released ||
                own.clicked || own.unownedFileSelection || own.text!==null || streaming || editor.innerText!==own.initialText ||
                own.dailyChooserInput || own.dailyDropPending || selected?.length===0 ||
                (selected?.length||0)!==index || chips.length!==index ||
                (own.dailyVerifiedChips?.length||0)!==index ||
                (own.dailyVerifiedChips||[]).some(({chip,src})=>!chips.includes(chip)||previewImage(chip)!==src))
                return 'DWD_DRAFT_CHANGED';
            if([...document.querySelectorAll('[role=dialog],[aria-modal=true]')].some(node=>node.getClientRects().length))
                return 'DWD_MENU_BUSY';
            const openMenu=uploadMenuItems();
            if(openMenu.length>1 || (args.background && openMenu.length)) return 'DWD_MENU_BUSY';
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
            const eligible=withinComposer.length || args.background ? withinComposer : inputs;
            if(args.useInput && eligible.length===1){
                const input=eligible[0];
                own.dailyChooserInput=input;
                if(args.background) return own.acceptProgrammaticFiles(input,transfer.files) ?
                    'DWD_INPUT_FILLED' : 'DWD_FILE_CHANGED';
                input.files=transfer.files;
                if(input.files.length!==1 || input.files[0].name!==name || input.files[0].size!==bytes.length)
                    return 'DWD_FILE_CHANGED';
                input.dispatchEvent(new Event('input',{bubbles:true,composed:true}));
                input.dispatchEvent(new Event('change',{bubbles:true,composed:true}));
                return own.selectedFiles?.length===index+1 ? 'DWD_INPUT_FILLED' : 'DWD_FILE_CHANGED';
            }
            const zones=[...document.querySelectorAll('.xap-uploader-dropzone')].filter(node=>
                node.getClientRects().length && !node.closest('user-query,model-response,[aria-hidden=true]') &&
                (!args.background || form.contains(node) || node.contains(form)));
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
            own.backgroundDrop=args.background ? transfer : null;
            try {
                dropZone.dispatchEvent(dragEvent('drop'));
            } finally {
                own.backgroundDrop=null;
            }
            if(own.unownedFileSelection || own.selectedFiles!==selected) return 'DWD_DRAFT_CHANGED';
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
            elif '"DWD_MENU_BUSY"' in status:
                detail = "网页菜单或对话框正被占用，保留原状"
            else:
                detail = "网页拖放前的草稿或附件核对未通过"
            raise AttachmentUploadError(picker_failure + " · " + detail, retryable=False)
        if '"DWD_INPUT_FILLED"' in status:
            self.report_progress("file-selected", index + 1, total)
            return "input"
        self.report_progress("drop-dispatched", index + 1, total)
        return "drop"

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
                     not_clicked=None, settings=None, retrying=False, history_boundary=None, receipt_claim=None):
        file_order = [(Path(f).name, Path(f).stat().st_size) for f in files]
        expected_files = sorted(file_order)
        composer = (GEMINI_FORM_PROBE + "if(!editor || !form) return 'DWD_COMPOSER_UNAVAILABLE';"
                    if self.background else GEMINI_FORM)
        boundary_probe = ""
        if history_boundary:
            boundary_probe = GEMINI_NATIVE_CLICK + "if(!nativeClickBoundary(" + json.dumps(history_boundary) + ")) " + \
                "return 'DWD_BOUNDARY_CHANGED';"
        prepared = self.evaluate(target, NATIVE_CLICK_WAIT + composer + GEMINI_DRAFT_MATCH + GEMINI_REGISTERED_IMAGE + "const key=" + json.dumps(key) +
            ", replaceText=" + json.dumps(replace_text) + ", expectedFiles=" + json.dumps(expected_files) +
            ", fileOrder=" + json.dumps(file_order) + ", resumeText=" + json.dumps(resume_text) +
             ", sendText=" + json.dumps(text.replace("\r\n", "\n").strip()) + ", retrying=" + json.dumps(retrying) +
             ", background=" + json.dumps(self.background) +
             ", registeredSingleImage=" + json.dumps(self.registered_single_image) +
              ", requireExistingUploadOwner=" + json.dumps(getattr(self, "require_existing_upload_owner", False)) +
              ", retryUploadFrom=" + json.dumps(self.retry_upload_from) +
              ", uploadHash=" + json.dumps((self.upload_hashes or [None])[0]) +
              ", historyBoundary=" + json.dumps(history_boundary) +
             ", attempt=" + json.dumps((receipt_claim or {}).get("attempt")) + ";" + GEMINI_OWNED_DRAFT + boundary_probe + """
             return (async()=>{
            if(priorNativeClickPending()) return 'DWD_EARLIER_CLICK';
            const previous=window.__dailyWorkDeskOwnedDraft;
             if(background && [...document.querySelectorAll('[role=dialog],[role=menu],[aria-modal=true]')].some(
                 n=>n.getClientRects().length && !n.closest('[hidden],[aria-hidden=true]'))) return 'DWD_COMPOSER_BUSY';
             if(background && previous?.key===key && previous.unownedFileSelection) return 'DWD_MANUAL_DRAFT';
             const expectedOwner=previous && (!background || (previous.background && previous.acceptProgrammaticFiles &&
                 typeof previous.initialText==='string' && !previous.initialText.trim())) &&
                  (!registeredSingleImage || (previous.registeredSingleImage && previous.form===form &&
                      (previous.uploadHash===undefined || previous.uploadHash===uploadHash) &&
                     previous.epoch===String(performance.timeOrigin) &&
                     (previous.attempt===attempt || previous.attempt===retryUploadFrom))) &&
                 JSON.stringify(previous.expectedFiles)===JSON.stringify(expectedFiles);
             if(expectedOwner){
                 const resume=canResumePrepared(key,sendText) ? 'DWD_PREPARED' : canResumeUpload(key) ? 'DWD_RESUME' : null;
                 if(resume){
                      if(registeredSingleImage && previous.uploadHash===undefined){
                          const retained=previous.verifiedFileHandoff?.file;
                          if(!retained || !uploadHash || !globalThis.crypto?.subtle) return 'DWD_ATTACHMENT_CONFLICT_OWNER';
                          try {
                              const digest=await crypto.subtle.digest('SHA-256',await retained.arrayBuffer());
                              if(btoa(String.fromCharCode(...new Uint8Array(digest)))!==uploadHash ||
                                  window.__dailyWorkDeskOwnedDraft!==previous || !form.isConnected ||
                                  previous.verifiedFileHandoff?.file!==retained ||
                                  !(resume==='DWD_PREPARED' ? canResumePrepared(key,sendText) : canResumeUpload(key)))
                                  return 'DWD_ATTACHMENT_CONFLICT_OWNER';
                          } catch {
                              return 'DWD_ATTACHMENT_CONFLICT_OWNER';
                          }
                          previous.uploadHash=uploadHash;
                      }
                     if(registeredSingleImage && previous.attempt!==attempt){
                          const evidence=registeredImagePreview(previous,key,fileOrder[0][0]);
                          if(evidence.startsWith('DWD_ATTACHMENT_CONFLICT')) return evidence;
                          previous.attempt=attempt;
                     }
                      return resume;
                 }
             }
             if(requireExistingUploadOwner) return 'DWD_ATTACHMENT_CONFLICT_OWNER';
             if(background && (editor?.innerText.trim() || chips.length || (registeredSingleImage && registeredImageCandidates().length) ||
                 [...form.querySelectorAll('input[type=file]')].some(input=>input.files?.length)))
                 return 'DWD_MANUAL_DRAFT';
            if(retrying && (!previous || previous.key!==key || editor!==previous.editor || !editor ||
                streaming || chips.length || previous.clicked || previous.text!==null ||
                previous.selectedFiles?.length===0 || editor.innerText!==previous.initialText))
                return 'DWD_RETRY_DRAFT_CHANGED';
            if (!editor || streaming || chips.length || (!replaceText && editor.innerText.trim() &&
                (resumeText===null || !draftMatches(editor,resumeText))))
                throw Error('Draft busy');
            previous?.selectionObserver?.abort();
            previous?.dailyActivation?.abort();
             const draft={key, editor, initialText:editor.innerText, text:null, chips:[], clicked:false, background,
                expectedFiles, replaceText, selectedFiles:null, selectionObserver:new AbortController()};
            if(registeredSingleImage){
                Object.assign(draft,{registeredSingleImage,attempt,form,uploadHash,historyBoundary,epoch:String(performance.timeOrigin),
                     imageBaseline:new Set([...chips,...form.querySelectorAll('img,a[href],[data-file-name],'+
                         '[data-test-id*="attachment"],[data-testid*="attachment"],'+
                         '[data-test-id*="preview"],[data-testid*="preview"],[aria-label]')])});
            }
            window.__dailyWorkDeskOwnedDraft=draft;
             const sameFiles=(input,files)=>input.files?.length===files.length &&
                 files.every((file,i)=>input.files[i]===file);
            draft.recordDailySelection=input=>{
                if(!input || input.type!=='file' || !input.files?.length || draft.released) return false;
                 if(background && (draft.backgroundSelection?.input!==input ||
                     !sameFiles(input,draft.backgroundSelection.files))) return false;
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
             if(expectedFiles.length){
                 const options={capture:true,signal:draft.selectionObserver.signal};
                 if(background){
                     const confirmedInputs=new WeakMap();
                     draft.acceptProgrammaticFiles=(input,files)=>{
                         if(window.__dailyWorkDeskOwnedDraft!==draft || draft.unownedFileSelection ||
                             !editor.isConnected || !input.isConnected || input.files?.length) return false;
                         const expected=[...files];
                         if(registeredSingleImage && (!form.contains(input) || expected.length!==1 ||
                             draft.verifiedFileHandoff || registeredImageCandidates().length)) return false;
                         input.files=files;
                         if(!sameFiles(input,expected)) return false;
                         draft.backgroundSelection={input,files:expected};
                         try {
                             if(!draft.recordDailySelection(input)) return false;
                             confirmedInputs.set(input,expected);
                             if(registeredSingleImage)
                                 draft.verifiedFileHandoff={input,file:expected[0],at:performance.now()};
                             input.dispatchEvent(new Event('input',{bubbles:true,composed:true}));
                             input.dispatchEvent(new Event('change',{bubbles:true,composed:true}));
                             return !draft.unownedFileSelection && window.__dailyWorkDeskOwnedDraft===draft;
                         } finally {
                             draft.backgroundSelection=null;
                         }
                     };
                     const watchSelection=event=>{
                         const input=event.target;
                         if(input?.type!=='file') return;
                         if(registeredSingleImage){
                             if((form.contains(input) || draft.verifiedFileHandoff?.input===input) &&
                                 (event.isTrusted || draft.backgroundSelection?.input!==input ||
                                     (input.files?.length && !sameFiles(input,draft.backgroundSelection.files))))
                                 draft.unownedFileSelection=true;
                             return;
                         }
                         if(!input.files?.length) return;
                         const confirmed=confirmedInputs.get(input);
                         if(!confirmed || !sameFiles(input,confirmed)) draft.unownedFileSelection=true;
                     };
                     document.addEventListener('change',watchSelection,options);
                     if(registeredSingleImage) document.addEventListener('input',watchSelection,options);
                     document.addEventListener('drop',event=>{
                         const transfer=event.dataTransfer;
                         if(transfer?.files?.length && transfer!==draft.backgroundDrop) draft.unownedFileSelection=true;
                     },options);
                     document.addEventListener('paste',event=>{
                         const clipboard=event.clipboardData;
                         if(clipboard?.files?.length || [...(clipboard?.items || [])].some(item=>item.kind==='file'))
                             draft.unownedFileSelection=true;
                     },options);
                 } else {
                     document.addEventListener('change',event=>draft.recordDailySelection(event.target),options);
                 }
             }})();""")
        preparation = prepared.split('### Ran', 1)[0]
        if self.registered_single_image:
            issue = self.registered_preview_issue(preparation)
            if issue:
                return issue
        if '"DWD_RETRY_DRAFT_CHANGED"' in preparation:
            return "附件上传失败，未点击发送；等待原页草稿核对"
        if '"DWD_BOUNDARY_CHANGED"' in preparation:
            self.observe_upload("page-changed")
            return "发送前 Gemini 原生历史锚点变化，等待重新核对"
        if '"DWD_MANUAL_DRAFT"' in preparation:
            self.observe_upload("draft-conflict")
            return "原页有人工草稿或附件，保留原内容"
        if '"DWD_COMPOSER_BUSY"' in preparation:
            self.observe_upload("composer-not-ready")
            return "原页菜单或对话框正被占用，保留原状"
        if '"DWD_COMPOSER_UNAVAILABLE"' in preparation:
            self.observe_upload("composer-not-ready")
            return "原页后台编辑器尚未就绪，等待核对输入区"
        if '"DWD_EARLIER_CLICK"' in preparation:
            self.observe_upload("prior-receipt-pending")
            return "等待上一轮 Gemini 原生回执"
        try:
            if self.background and not self.registered_single_image:
                self.observe_upload("composer-not-ready")
                self.apply_model(target, settings)
            return self.send_owned(target, key, text, files, executable, claim_prepared, replace_text, not_clicked, settings,
                                   resume_upload='"DWD_RESUME"' in preparation,
                                   resume_prepared='"DWD_PREPARED"' in preparation,
                                   history_boundary=history_boundary, receipt_claim=receipt_claim)
        except AttachmentPreviewPending as exc:
            self.observe_upload("attachment-preview-pending")
            return ATTACHMENT_PREVIEW_WAIT + " · " + str(exc)
        except AttachmentUploadError:
            # The chooser may have taken effect before its confirmation returned.
            # Retain prior verified files and let the next pass recheck this draft.
            raise
        except (RuntimeError, OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError):
            if not self.background:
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
                owned.unownedFileSelection ||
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

    def wait_attachment_settle(self, target, readiness, file_count):
        """Require continuous composer readiness before taking the send claim."""
        seconds = getattr(self, "attachment_settle", 5)
        self.report_progress("attachment-settle", file_count, file_count)
        deadline = time.monotonic() + seconds + 18
        stable_since = None
        last_flags = None
        ready_samples = 0
        while True:
            result = self.evaluate(target, readiness + "return 'DWD_READY_'+flags+'_END';").split('### Ran', 1)[0]
            now = time.monotonic()
            if '"DWD_UPLOAD_FAILED"' in result:
                return "附件上传失败，未点击发送 · Gemini 原页显示附件失败"
            if '"DWD_BOUNDARY_CHANGED"' in result or '"DWD_DRAFT_CHANGED"' in result:
                return "发送前原页或草稿发生变化，未点击发送"
            if '"DWD_EARLIER_CLICK"' in result:
                return "等待上一轮 Gemini 原生回执"
            match = re.search(r'"DWD_READY_([01]*)_END"', result)
            if match:
                if stable_since is None or match.group(1) != last_flags:
                    stable_since, last_flags = now, match.group(1)
                    ready_samples = 0
                ready_samples += 1
                if ready_samples >= 2 and now - stable_since >= seconds:
                    return None
            else:
                stable_since, last_flags, ready_samples = None, None, 0
            if now >= deadline:
                return ATTACHMENT_PREVIEW_WAIT + " · 附件或发送按钮未持续就绪，未点击发送"
            time.sleep(min(.5, max(0, deadline - now)))

    def send_owned(self, target, key, text, files, executable, claim_prepared, replace_text, not_clicked=None, settings=None,
                   resume_upload=False, resume_prepared=False, history_boundary=None, receipt_claim=None):
        daily = self.background or (is_default_chrome(self.reader.profile) and not getattr(self.reader, "debug_endpoint", None))
        registered_image = self.registered_single_image
        if files and not resume_prepared and (not resume_upload or (daily and not registered_image and
                self.verified_daily_attachment_prefix(target, key, files) < len(files))):
            self.upload_attachments(target, files, executable, replace_text, key)
        # Verify the exact files visible in the composer before filling or sending.
        images = [Path(f).name for f in files if (mimetypes.guess_type(f)[0] or "").startswith("image/")]
        args = ("const key=" + json.dumps(key) + ";const expected=" + json.dumps([Path(f).name for f in files]) +
                ";const imageNames=" + json.dumps(images) +
                ";const background=" + json.dumps(self.background) +
                ";const registeredSingleImage=" + json.dumps(registered_image) +
                ";const singleImage=" + json.dumps(len(files) == 1 and
                    (mimetypes.guess_type(files[0])[0] or "").startswith("image/")) +
                ";const text=" + json.dumps(text.replace("\r\n", "\n").strip()) + ";")
        args += GEMINI_REGISTERED_IMAGE + r"""
            function sameImage(draft){
                return draft.previewImage && chips.length===1 && previewImage(chips[0])===draft.previewImage;
            }
        """ + GEMINI_PREVIEW_ORDER + r"""
            function matchesPreview(){
                const draft=window.__dailyWorkDeskOwnedDraft;
                if(draft?.unownedFileSelection) return false;
                if(registeredSingleImage)
                    return !!draft?.registeredImage && registeredImagePreview(draft,key,expected[0])==='DWD_ATTACHMENT_VERIFIED';
                if(singleImage && chips.length===1 && previewImage(chips[0])){
                    if(draft?.key===key && draft.editor===editor && draft.selectedFiles?.length===1 &&
                        draft.selectedFiles[0]===expected[0] && (!draft.previewImage || sameImage(draft))) return true;
                }
                return previewOrder()!==null;
            }"""
        upload_health = GEMINI_UPLOAD_HEALTH
        verify = """
            if(!matchesPreview()){
                if(registeredSingleImage) return registeredImagePreview(window.__dailyWorkDeskOwnedDraft,key,expected[0]);
                throw Error('Attachment preview mismatch');
            }
            if(!editor || streaming){
                if(registeredSingleImage) return 'DWD_COMPOSER_UNAVAILABLE';
                throw Error('Draft unavailable');
            }"""
        if registered_image:
            self.report_progress("preview", 1, 1)
            self.observe_upload("attachment-preview-wait")
            for _ in range(16):
                preview = self.evaluate(target, GEMINI_FORM + args + r"""
                    const draft=window.__dailyWorkDeskOwnedDraft;
                    if(draft?.form!==form || draft?.epoch!==String(performance.timeOrigin)) return 'DWD_BOUNDARY_CHANGED';
                    const evidence=registeredImagePreview(draft,key,expected[0],true);
                    if(evidence==='DWD_ATTACHMENT_WAIT' && performance.now()-draft.verifiedFileHandoff.at>=30000)
                        return 'DWD_ATTACHMENT_TIMEOUT';
                    return evidence;""").split('### Ran', 1)[0]
                if '"DWD_ATTACHMENT_VERIFIED"' in preview:
                    break
                if '"DWD_BOUNDARY_CHANGED"' in preview:
                    self.observe_upload("page-changed")
                    return "原页文档实例或编辑区已变化，等待核对附件"
                if '"DWD_ATTACHMENT_CONFLICT' in preview:
                    return self.registered_preview_issue(preview)
                if '"DWD_ATTACHMENT_TIMEOUT"' in preview:
                    self.observe_upload("attachment-preview-pending")
                    return ATTACHMENT_PREVIEW_WAIT + " · 原页图片预览超过 30 秒未就绪"
                time.sleep(.25)
            else:
                return self.registered_preview_issue(preview if '"DWD_ATTACHMENT_WAIT' in preview else '"DWD_ATTACHMENT_WAIT"')
            self.observe_upload("draft-conflict")
        elif files:
            self.report_progress("preview", 0, len(files))
            for attempt in range(40):
                preview = self.evaluate(target, GEMINI_FORM + args +
                    "return !streaming && matchesPreview() ? 'DWD_VERIFIED' : 'DWD_WAIT';")
                if '"DWD_VERIFIED"' in preview.split('### Ran', 1)[0]:
                    break
                time.sleep(.25)
            else:
                if self.has_pending_upload(target, key):
                    return ATTACHMENT_PREVIEW_WAIT + " · 未能将全部文件与原页预览逐一对应，未点击发送"
                raise AttachmentUploadError("未能将全部文件与原页预览逐一对应")
        if not resume_prepared:
            self.report_progress("text")
        filled = self.evaluate(target, GEMINI_FORM + args + verify + GEMINI_DRAFT_MATCH + GEMINI_OWNED_DRAFT + """
            if (!owned || owned.key!==key || owned.editor!==editor) throw Error('Draft owner changed');
            if (expected.length && owned.selectedFiles?.length!==expected.length) throw Error('File selection not verified');
            if(owned.text!==null){
                if(!canResumePrepared(key,text)) throw Error('Draft changed');
                return 'DWD_TEXT_READY';
            }
            if(editor.innerText!==owned.initialText) throw Error('Draft changed');
            owned.chips=chips.slice();
            owned.imageSources=chips.map(previewImage);
            if(singleImage && !registeredSingleImage && chips.length===1) owned.previewImage=previewImage(chips[0]);
            if(draftMatches(editor, text)){owned.text=text;return 'DWD_TEXT_READY';}
            editor.focus({preventScroll:background});
            if(registeredSingleImage && (!editor.isConnected || !form.isConnected ||
                chips.some(chip=>!chip.isConnected))) return 'DWD_ATTACHMENT_WAIT_REMOUNT';
            if(registeredSingleImage && !matchesPreview()) return registeredImagePreview(owned,key,expected[0]);
            if(background && (!editor.isConnected || window.__dailyWorkDeskOwnedDraft!==owned || owned.unownedFileSelection ||
                editor.innerText!==owned.initialText || chips.some(chip=>!chip.isConnected)))
                throw Error('Draft changed during editor focus');
            const selection=window.getSelection(), range=document.createRange();
            range.selectNodeContents(editor);
            selection.removeAllRanges();
            selection.addRange(range);
            if(!document.execCommand(text ? 'insertText' : 'delete', false, text)) throw Error('Cannot fill');
            if(background && !draftMatches(editor, text)) throw Error('Original page did not retain draft');
            owned.text=text;
            return 'DWD_TEXT_READY';""")
        filled = filled.split('### Ran', 1)[0]
        if registered_image and '"DWD_COMPOSER_UNAVAILABLE"' in filled:
            self.observe_upload("composer-not-ready")
            return "填写正文前编辑区正在切换，等待本批重新核对"
        if registered_image and '"DWD_TEXT_READY"' not in filled:
            return self.registered_preview_issue(filled,
                                                 "填写正文前原页草稿已变化")
        ready = GEMINI_FORM + args + GEMINI_DRAFT_MATCH + GEMINI_OWNED_DRAFT + upload_health + r"""
            if(registeredSingleImage && (owned?.form!==form || owned.epoch!==String(performance.timeOrigin)))
                return 'DWD_BOUNDARY_CHANGED';
        """ + verify + r"""
            if(!owned || owned.key!==key || owned.editor!==editor ||
                (expected.length && owned.selectedFiles?.length!==expected.length) ||
                (!registeredSingleImage && (owned.previewImage ? !sameImage(owned) : chips.some(chip=>{
                    const i=owned.chips.indexOf(chip);
                    return i<0 || previewImage(chip)!==owned.imageSources[i];
                }))))
                throw Error('Draft owner changed');
            if(!draftMatches(editor, text)) return 'DWD_DRAFT_CHANGED';
            const send=[...document.querySelectorAll('button')].filter(b=>b.getClientRects().length &&
                !b.disabled && b.getAttribute('aria-disabled')!=='true' &&
                (!background || form.contains(b)) &&
                (/^(发送|发送消息|发送提示|发送提示词|提交|Send|Send message|Send prompt|Submit)$/i.test((b.getAttribute('aria-label')||b.title||'').trim()) ||
                 (form.contains(b) && b.getAttribute('data-test-id')==='send-button')));
            if(send.length!==1){
                return 'DWD_SEND_UNAVAILABLE';
            }
            const flags=registeredSingleImage || singleImage && sameImage(owned) ? '1' : previewOrder().map((chip,i)=>{
                return imageNames.includes(expected[i]) && previewImage(chip) ? '1' : '0';
            }).join('');"""
        if settings:
            ready += MODEL_CHECK + "if(!matchesGeminiSettings(" + json.dumps(settings, ensure_ascii=False) + ")) " \
                "throw Error('Selected model or thinking level changed');"
        if history_boundary:
            ready += NATIVE_CLICK_WAIT + GEMINI_NATIVE_CLICK + "const boundary=" + json.dumps(history_boundary) + ";"
            ready += """
                if(priorNativeClickPending()) return 'DWD_EARLIER_CLICK';
                if(!nativeClickBoundary(boundary)) return 'DWD_BOUNDARY_CHANGED';"""
        if files:
            fault = self.wait_attachment_settle(target, ready, len(files))
            if fault:
                return fault
        if claim_prepared:
            self.report_progress("claim")
            response = self.evaluate(target, ready + "return 'DWD_READY_'+flags+'_END';")
            response = response.split('### Ran', 1)[0]
            if '"DWD_BOUNDARY_CHANGED"' in response:
                self.observe_upload("page-changed")
                return "发送前 Gemini 原生历史锚点变化，等待重新核对"
            if '"DWD_EARLIER_CLICK"' in response:
                self.observe_upload("prior-receipt-pending")
                return "等待上一轮 Gemini 原生回执"
            if '"DWD_UPLOAD_FAILED"' in response:
                return "附件上传失败，未点击发送 · Gemini 原页显示附件失败"
            if '"DWD_UPLOAD_BUSY"' in response or '"DWD_DRAFT_CHANGED"' in response:
                return "发送前附件或草稿已变化，未点击发送"
            if '"DWD_SEND_UNAVAILABLE"' in response:
                self.observe_upload("send-control-not-ready")
                return "原页后台未找到唯一可用的发送按钮，保留本轮草稿"
            if registered_image:
                issue = self.registered_preview_issue(response)
                if issue:
                    return issue
            if '"DWD_COMPOSER_UNAVAILABLE"' in response:
                self.observe_upload("composer-not-ready")
                return "领取发送前原页编辑区忙碌，等待本批重新核对"
            match = re.search(r'"DWD_READY_([01]*)_END"', response)
            if not match:
                raise RuntimeError("Cannot verify prepared attachments")
            flags = match.group(1)
            self.observe_upload("prior-receipt-pending")
            claim = claim_prepared(flags)
            if claim == "expired":
                if not self.background:
                    self.release_owned_draft(target, key)
                return "超过 15 分钟未投递，已过期"
            if not claim:
                return "等待核对本轮领取状态"
            ready += "if(flags!==" + json.dumps(flags) + ") throw Error('Attachment changed');"
        self.report_progress("click")
        self.observe_upload("receipt-pending")
        page_visibility = None
        if receipt_claim:
            click_status = ("return 'DWD_CLICKED_'+visibility.toUpperCase();" if self.background else
                            "return 'DWD_CLICKED';")
            click_code = ("let started=false;try{" + ready +
                          "const click=armNativeClick(owned,boundary," + json.dumps(receipt_claim) + ");" +
                          ("const visibility=document.visibilityState;" if self.background else "") +
                          "owned.selectionObserver.abort();owned.clicked=true;started=true;" +
                          "click.dispatch(send[0]);" + click_status +
                          "}catch(error){if(started) throw error;return 'DWD_NOT_CLICKED';}")
            try:
                result = self.evaluate(target, click_code)
            except TabNotObservable as exc:
                # The bound evaluator returned before running the click body.
                if not self.background:
                    raise
                released = not_clicked()
                if exc.observation_code == "page-changed":
                    self.observe_upload("page-changed")
                return released + " · " + str(exc)
            status = result.split('### Ran', 1)[0]
            if any(("\"" + value + "\"") in status for value in
                   ("DWD_NOT_CLICKED", "DWD_BOUNDARY_CHANGED", "DWD_EARLIER_CLICK", "DWD_SEND_UNAVAILABLE",
                    "DWD_COMPOSER_UNAVAILABLE", "DWD_UPLOAD_FAILED", "DWD_UPLOAD_BUSY",
                    "DWD_DRAFT_CHANGED")) or '"DWD_ATTACHMENT_' in status:
                released = not_clicked()
                if '"DWD_BOUNDARY_CHANGED"' in status:
                    self.observe_upload("page-changed")
                if '"DWD_EARLIER_CLICK"' in status:
                    return "等待上一轮 Gemini 原生回执"
                if '"DWD_SEND_UNAVAILABLE"' in status:
                    return "原页后台发送按钮在点击前不可用，保留本轮草稿"
                if registered_image:
                    issue = self.registered_preview_issue(status)
                    if issue:
                        return released + " · " + issue
                return released
            click_match = re.search(r'"DWD_CLICKED(?:_(VISIBLE|HIDDEN))?"', status)
            if not click_match:
                raise RuntimeError("Cannot verify click outcome")
            if click_match.group(1):
                page_visibility = click_match.group(1).lower()
        else:
            result = self.evaluate(target, "let started=false;try{" + ready +
                                   "owned.selectionObserver.abort();owned.clicked=true;started=true;" +
                                   "send[0].click();return 'DWD_CLICKED';" +
                                   "}catch(error){if(started) throw error;return 'DWD_NOT_CLICKED';}")
            status = result.split('### Ran', 1)[0]
            if any(('"'+value+'"') in status for value in
                   ("DWD_NOT_CLICKED", "DWD_BOUNDARY_CHANGED", "DWD_EARLIER_CLICK", "DWD_SEND_UNAVAILABLE",
                    "DWD_COMPOSER_UNAVAILABLE", "DWD_UPLOAD_FAILED", "DWD_UPLOAD_BUSY",
                    "DWD_DRAFT_CHANGED")) or '"DWD_ATTACHMENT_' in status:
                released = not_clicked() if not_clicked else "发送前原页或附件状态变化，未点击发送"
                if '"DWD_UPLOAD_FAILED"' in status:
                    return "附件上传失败，未点击发送 · Gemini 原页显示附件失败"
                if '"DWD_UPLOAD_BUSY"' in status:
                    return released + " · 原页仍在上传附件"
                return released
            if '"DWD_CLICKED"' not in status:
                raise RuntimeError("Cannot verify click outcome")
        if page_visibility:
            self.report_progress("receipt", page_visibility=page_visibility)
        else:
            self.report_progress("receipt")
        self.observe_upload("receipt-pending")
        self.receipt_check_due = True
        return "已点击发送，等待原对话消息回执"


NATIVE_CLICK_WAIT = r"""
    function priorNativeClickPending(){
        const ledger=window.__dailyWorkDeskNativeClicks;
        ledger?.read();
        return !!ledger?.active;
    }
"""


GEMINI_NATIVE_CLICK = r"""
    function nativeUserTurns(){
        const turns=[];
        for(const group of document.querySelectorAll('.conversation-container')){
            // Angular skips layout for earlier turns as the new message scrolls into view.
            if(group.closest('[hidden],[aria-hidden=true]')) continue;
            const queries=[...group.querySelectorAll('user-query')].filter(n=>
                n.closest('.conversation-container')===group && !n.closest('[hidden],[aria-hidden=true]'));
            if(queries.length===1)
                turns.push({group,query:queries[0],id:/^[0-9a-f]{8,64}$/i.test(group.id) ? group.id : null});
        }
        return turns;
    }
    function nativeClickBoundary([anchor,epoch]){
        if(anchor==='current') return !!epoch && epoch===String(performance.timeOrigin);
        const turns=nativeUserTurns(), tail=turns.at(-1);
        return !!epoch && epoch===String(performance.timeOrigin) && !!tail?.id && '用户:'+tail.id===anchor &&
            turns.filter(turn=>turn.id===tail.id).length===1;
    }
    function armNativeClick(draft,[anchor,epoch],claim){
        const earlier=nativeUserTurns();
        const originalGroups=new Set(earlier.map(turn=>turn.group));
        const originalIds=new Set(earlier.map(turn=>turn.id));
        const route=location.origin+location.pathname;
        const hadDraft=!!draft.editor.innerText.trim();
        const ledger=window.__dailyWorkDeskNativeClicks ||= {
            active:null, confirmed:[],
            read(){
                this.active?.refresh();
                this.confirmed=this.confirmed.filter(entry=>performance.now()-entry.at<900000);
                return this.confirmed.map(entry=>entry.proof);
            }
        };
        if(ledger.active) throw Error('Earlier send is still awaiting its native receipt');
        let pending=null, stopped=false, dispatching=false;
        const listeners=new AbortController();
        const observer=new MutationObserver(()=>inspect(false));
        const deadline=performance.now()+180000;
        const timeout=setTimeout(stop,180000);
        const verifier={key:draft.key,stop, refresh:()=>inspect(false), dispatch(button){
            dispatching=true;
            try { button.click(); }
            finally { dispatching=false; }
            inspect(true);
        }};
        function stop(){
            if(stopped) return;
            stopped=true;
            listeners.abort();
            observer.disconnect();
            clearTimeout(timeout);
            if(ledger.active===verifier) ledger.active=null;
        }
        function composerCleared(){
            if(!hadDraft && !(draft.expectedFiles?.length && !draft.chips?.some(chip=>chip.isConnected))) return false;
            if(draft.editor.isConnected) return !draft.editor.innerText.trim();
            const composer=draft.form?.isConnected ? draft.form : document;
            const editors=[...composer.querySelectorAll('rich-textarea [contenteditable],.ql-editor[contenteditable],[contenteditable][role=textbox]')]
                .filter(node=>node.isContentEditable && !node.closest('user-query,model-response,[hidden],[aria-hidden=true]'));
            return editors.length===1 && !editors[0].innerText.trim();
        }
        function inspect(clickTurn){
            if(stopped || !draft.clicked) return;
            if(performance.now()>=deadline || epoch!==String(performance.timeOrigin) ||
               route!==location.origin+location.pathname ||
               window.__dailyWorkDeskOwnedDraft!==draft) {stop();return;}
            const turns=nativeUserTurns();
            let after;
            if(anchor==='current'){
                const last=turns.at(-1);
                if(!last || originalGroups.has(last.group) || (last.id && originalIds.has(last.id))) return;
                // Ignore old rows being lazily mounted while Gemini creates the outgoing question.
                const compact=s=>(s||'').replace(/\s+/g,' ').trim();
                const expected=compact(draft.text);
                const shown=[...last.query.querySelectorAll('.query-text')].map(node=>{
                    const copy=node.cloneNode(true);
                    copy.querySelectorAll('[hidden],.screen-reader-user-query-label,.cdk-visually-hidden,.sr-only,.visually-hidden')
                        .forEach(el=>el.remove());
                    const lines=[...copy.querySelectorAll('.query-text-line')];
                    return compact(lines.length ? lines.map(line=>line.textContent).join('\n') : copy.textContent);
                });
                if(expected ? !shown.includes(expected) : shown.some(Boolean)) return;
                after=[last];
            }else{
                const anchors=turns.filter(turn=>turn.id && '用户:'+turn.id===anchor);
                if(anchors.length>1) {stop();return;}
                if(!anchors.length) return;
                after=turns.slice(turns.indexOf(anchors[0])+1);
            }
            if(after.length>1) {stop();return;}
            if(!after.length) return;
            const next=after[0];
            if(originalGroups.has(next.group) || (next.id && originalIds.has(next.id))) {stop();return;}
            if(!pending){
                if(!clickTurn && !composerCleared()) return;
            } else if(next.group!==pending.group){
                // An optimistic row can disappear one mutation before its durable replacement.
                if(pending.group.isConnected || (pending.id && pending.id!==next.id)) {stop();return;}
                if(!composerCleared()) return;
            }
            pending=next;
            if(!next.id || next.query.closest('pending-request')) return;
            ledger.confirmed.push({at:performance.now(),proof:{...claim,pageEpoch:epoch,nativeId:'用户:'+next.id}});
            ledger.confirmed=ledger.confirmed.slice(-8);
            stop();
        }
        // The verified button can synchronously generate a trusted submit/input event itself.
        const interrupt=event=>{if(event.isTrusted && draft.clicked && !dispatching) stop();};
        for(const type of ['pointerdown','click','auxclick','keydown','beforeinput','input','paste','drop','submit'])
            document.addEventListener(type,interrupt,{capture:true,signal:listeners.signal});
        observer.observe(document.body,{childList:true,subtree:true,attributes:true,
            characterData:true,attributeFilter:['id','data-query-id','aria-hidden']});
        ledger.active=verifier;
        return verifier;
    }
"""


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
            const slot=chip.closest('.file-preview-container,uploader-file-preview,.file-preview') || chip;
            if(!slot || slot.closest('user-query,model-response,[aria-hidden=true]') ||
                (scope && (!scope.contains(chip) || !scope.contains(slot)))) return null;
            for(let card=slot;card && card!==scope;card=card.parentElement){
                if(card.querySelector('[contenteditable=true],user-query,model-response') ||
                    files.some(other=>other!==chip && card.contains(other))) break;
                const buttons=[...card.querySelectorAll('button,[role=button]')].filter(b=>b.getClientRects().length &&
                    !b.disabled && b.getAttribute('aria-disabled')!=='true' && !b.closest('[hidden],[aria-hidden=true]') &&
                    [b.getAttribute('aria-label'),b.title,b.getAttribute('data-test-id'),b.innerText].some(value=>
                        /^(?:移除|删除|关闭)(?:文件|附件|图片|预览)?|^(?:Remove|Delete|Close)\b/i.test((value||'').trim())));
                if(buttons.length) return buttons.length===1 ? buttons[0] : null;
            }
            return null;
        });
        return controls.some(b=>!b) || new Set(controls).size!==files.length ? null : controls;
    }
'''

GEMINI_OWNED_DRAFT = r'''
    const owned=window.__dailyWorkDeskOwnedDraft;
    function canResumeUpload(key){
        return !!key && owned?.key===key && !!editor && owned.editor===editor && !owned.clicked && !streaming &&
            !owned.unownedFileSelection && owned.text===null && editor.innerText===owned.initialText && owned.selectedFiles?.length>0;
    }
    function canResumePrepared(key,text){
        return !!key && owned?.key===key && !!editor && owned.editor===editor && !owned.clicked && !owned.released &&
            !streaming && !owned.unownedFileSelection && owned.text===text && draftMatches(editor,text);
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
        return !!owned && !!editor && owned.editor===editor && !owned.clicked && !streaming && !owned.unownedFileSelection &&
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
        owned.dailyActivation?.abort();
        owned.dailyActivatedInputs=null;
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

GEMINI_FORM_PROBE = GEMINI_ACTIVE + """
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
    const streaming=geminiIsGenerating();
"""
GEMINI_FORM = GEMINI_FORM_PROBE + "if(!form) throw Error('Cannot verify composer');\n"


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


def deepseek_receipt_evidence(observed):
    """Collect only explicit native evidence; never infer a receipt from reply text or order."""
    output = observed.get("output", [])
    counts = defaultdict(int)
    for row in output:
        native_id = row.get("Id")
        if isinstance(native_id, str) and native_id:
            counts[native_id] += 1
    prompts = {row["Id"] for row in output
               if row.get("Author") == "用户" and counts.get(row.get("Id")) == 1}
    answers = defaultdict(list)
    if not observed.get("active") and not observed.get("excludedPartial"):
        for row in output:
            native_id = row.get("Id")
            parent_id = row.get("NativeParentId")
            if (row.get("Author") == "DeepSeek" and counts.get(native_id) == 1
                    and isinstance(parent_id, str) and parent_id in prompts):
                answers[parent_id].append(native_id)
    return {"NativePromptCount": len(prompts),
            "VerifiedPairs": [{"PromptId": prompt, "ReplyId": ids[0]}
                              for prompt, ids in answers.items() if len(ids) == 1]}


GEMINI_ARTIFACT_LIMIT = 12 * 1024 * 1024
_gemini_artifact_cache = {}
_gemini_artifact_output = {}
_gemini_artifact_attempts = {}
GEMINI_ARTIFACT_BATCH = 2
GEMINI_ARTIFACT_RETRY = 8
GEMINI_ARTIFACT_RECHECK = 90
GEMINI_ARTIFACT_CACHE_ENTRIES = 16

def gemini_artifact_type(data, content_type, kind):
    if kind == "image":
        if data.startswith(b"\x89PNG\r\n\x1a\n"): return ".png"
        if data.startswith(b"\xff\xd8\xff"): return ".jpg"
        if data[:6] in (b"GIF87a", b"GIF89a"): return ".gif"
        if data[:4] == b"RIFF" and data[8:12] == b"WEBP": return ".webp"
        return None
    if data.startswith(b"%PDF-"): return ".pdf"
    if data.startswith(b"PK\x03\x04"):
        import io
        import zipfile
        try:
            with zipfile.ZipFile(io.BytesIO(data)) as f:
                names = set(f.namelist())
                if "[Content_Types].xml" in names:
                    if "word/document.xml" in names: return ".docx"
                    if "xl/workbook.xml" in names: return ".xlsx"
                    if "ppt/presentation.xml" in names: return ".pptx"
        except (OSError, zipfile.BadZipFile):
            return None
    elif content_type in ("text/plain", "text/csv", "text/markdown"):
        try:
            t = data.decode("utf-8-sig")
            if "\x00" not in t and not t.lstrip().startswith(("<", "#!")):
                return {"text/plain":".txt", "text/csv":".csv", "text/markdown":".md"}[content_type]
        except UnicodeDecodeError:
            return None
    return None


def fetch_gemini_artifact(locator, kind, budget):
    url = urlsplit(locator)
    if (url.scheme != "https" or url.username or url.password or url.port is not None or url.fragment
        or not (url.hostname in ("gemini.google.com", "drive.usercontent.google.com") or
                re.fullmatch(r"(?:lh[0-9]+|blogger|ai)\.googleusercontent\.com", url.hostname or ""))):
        return None
    # No cookies, redirects, arbitrary destinations, or activation of export controls.
    opener = build_opener(NoRedirect())
    with opener.open(Request(locator, headers={"Accept": "image/*" if kind == "image" else "*/*"}), timeout=3) as response:
        content_type = response.headers.get_content_type()
        if int(response.headers.get("Content-Length", "0")) > budget: return None
        data = response.read(budget + 1)
        if not data or len(data) > budget: return None
        ext = gemini_artifact_type(data, content_type, kind)
        return (ext, data, False) if ext else None


def gemini_browser_artifact_reply(reader, target, locators, passive=False, kind="image"):
    if kind not in ("image", "document"):
        return []
    # Use only the already verified bound page. Blob content stays in its own origin;
    # cross-origin reads never carry credentials, and redirects are not followed.
    if not reader or not locators:
        return []
    fn = getattr(reader, "evaluate_bound", None) if passive else getattr(reader, "evaluate", None)
    if fn is None:
        return []
    script = "const locators=" + json.dumps(locators) + ", isFile=" + json.dumps(kind == "document") + ";" + r"""
    return (async()=>{
      const same=location.origin;
      const trusted=/^(?:lh[0-9]+|blogger|ai)\.googleusercontent\.com$/i;
      const results=await Promise.all(locators.map(async address=>{
        let u;
        try { u=new URL(address); } catch { return {Status:'invalid-locator'}; }
        if (!((u.protocol==='blob:' && u.origin===same) ||
            (u.protocol==='https:' && !u.port && !u.hash && !u.username && !u.password &&
                (u.origin===same || trusted.test(u.hostname) || (isFile && u.hostname==='drive.usercontent.google.com')))))
          return {Status:'unsupported-locator'};
        const controller=new AbortController();
        const timer=setTimeout(()=>controller.abort(),2500);
        try{
          const response=await fetch(u.href,{redirect:'error', credentials:u.origin===same?'same-origin':'omit',
              signal:controller.signal});
          if(!response.ok) return {Status:'http-'+response.status};
          const mime=(response.headers.get('Content-Type')||'').split(';')[0].toLowerCase();
          if(!isFile && !/^image\/(png|jpeg|gif|webp)$/.test(mime)) return {Status:'not-image'};
          if(isFile && /^(text\/html|application\/xhtml\+xml)$/.test(mime)) return {Status:'not-file'};
          const limit=(isFile?6:4)*1024*1024;
          if(Number(response.headers.get('Content-Length')||0)>limit || !response.body) return {Status:'preview-too-large'};
          const stream=response.body.getReader(), pieces=[]; let size=0;
          while(true) {
            const item=await stream.read();
            if(item.done) break;
            size+=item.value.length;
            if(size>limit){stream.cancel().catch(()=>{});return {Status:'preview-too-large'};}
            pieces.push(item.value);
          }
          const blob=new Blob(pieces,{type:mime});
          const data=await new Promise((resolve,reject)=>{
            const f=new FileReader();f.onload=()=>resolve(String(f.result).split(',',2)[1]);f.onerror=reject;f.readAsDataURL(blob);
          });
          return {Status:'ok',Data:data,Mime:mime};
        }catch(e){return {Status:e?.name==='AbortError'?'browser-timeout':'browser-unavailable'};}
        finally{clearTimeout(timer);}
      }));
      return 'DWD_SHARED_JSON_'+btoa(JSON.stringify(results));
    })();
    """
    try:
        raw = fn(target, script).split("### Ran", 1)[0]
        value = decode_extraction(raw)
        return value if isinstance(value, list) and len(value) == len(locators) else []
    except (RuntimeError, OSError, ValueError, TypeError, TabNotObservable):
        return []


def _read_gemini_artifact_bytes(encoded, mime, kind, preview=False):
    limit = (2 if preview else 6 if kind == "document" else 4) * 1024 * 1024
    if not isinstance(encoded, str) or not encoded or len(encoded) > 4 * ((limit + 2) // 3):
        return None
    try:
        data = base64.b64decode(encoded, validate=True)
    except ValueError:
        return None
    ext = gemini_artifact_type(data, mime, kind)
    if not ext or not data or len(data) > limit or (preview and ext != ".png"):
        return None
    return ext, data, preview


def _capture_gemini_batch(reader, target, passive, kind, entries):
    captured = {}
    available = [(key, loc) for key, loc, _ in entries if loc]
    if target and available:
        responses = gemini_browser_artifact_reply(reader, target, [loc for _, loc in available], passive, kind)
        for (key, _), got in zip(available, responses):
            if isinstance(got, dict) and got.get("Status") == "ok":
                item = _read_gemini_artifact_bytes(got.get("Data"), got.get("Mime"), kind)
                if item:
                    captured[key] = item
    preview = getattr(reader, "capture_generated_image_previews", None)
    if kind == "image" and target and preview:
        pending = [(key, loc, slot) for key, loc, slot in entries if key not in captured and slot is not None]
        if pending:
            try:
                selection = [(key[1].split(":", 1)[1], slot, loc) for key, loc, slot in pending]
                results = preview(target, selection)
            except (RuntimeError, OSError, ValueError, TypeError, TabNotObservable):
                results = []
            for (key, _, _), encoded in zip(pending, results or []):
                item = _read_gemini_artifact_bytes(encoded, None, kind, preview=True)
                if item:
                    captured[key] = item
    # One bounded, cookie-free fallback per kind. A missing asset must not
    # postpone the text of its reply until the next successful observation.
    attempted = False
    for key, loc, _ in entries:
        if key not in captured and not attempted and loc and loc.startswith("https://"):
            attempted = True
            try:
                captured[key] = fetch_gemini_artifact(loc, kind, GEMINI_ARTIFACT_LIMIT)
            except (OSError, ValueError, TimeoutError):
                pass
        old = _gemini_artifact_cache.pop(key, (None, None))[1]
        value = captured.get(key) or old
        if old != value:
            _gemini_artifact_output.pop(key, None)
        _gemini_artifact_attempts.pop(key, None)
        _gemini_artifact_attempts[key] = time.monotonic()
        if len(_gemini_artifact_attempts) > 512:
            _gemini_artifact_attempts.pop(next(iter(_gemini_artifact_attempts)))
        _gemini_artifact_cache[key] = (time.monotonic(), value)
        while len(_gemini_artifact_cache) > GEMINI_ARTIFACT_CACHE_ENTRIES:
            expired = next(iter(_gemini_artifact_cache))
            _gemini_artifact_cache.pop(expired)
            _gemini_artifact_output.pop(expired, None)


def collect_gemini_artifacts(messages, reader=None, target=None, passive=False):
    # Collect in this observation, including a reply which has no text.
    # Locators are transient and never enter the ledger or a diagnostic.
    queue = {"image": {}, "document": {}}
    output = []
    now = time.monotonic()
    for row in reversed(messages):
        entries = row.pop("NativeGeneratedArtifacts", None)
        row.pop("GeminiGeneratedArtifacts", None)
        if (not entries or not re.fullmatch(r"Gemini:r_[0-9a-fA-F]{8,64}", row.get("Id") or "")
                or not re.fullmatch(r"用户:[0-9a-fA-F]{8,64}", row.get("QuestionId") or "")):
            continue
        assets = []
        for i, item in enumerate(entries[:8], 1):
            if not isinstance(item, dict) or item.get("Kind") not in ("image", "document"):
                continue
            kind = item["Kind"]
            name = item.get("Name") or "Gemini 生成文件"
            name = re.sub(r'[\x00-\x1f<>:"/\\|?*]', "_", str(name)).strip(" .")[:80] or "Gemini 附件"
            asset = {"Kind": kind, "Name": f"Gemini 生成图片 {i}" if kind == "image" else name}
            assets.append(asset)
            loc = item.get("Url")
            loc = loc if isinstance(loc, str) and 0 < len(loc) <= 8192 else None
            slot = item.get("ImageIndex") if kind == "image" else None
            if type(slot) is not int or not 0 <= slot < 32:
                slot = None
            if loc is None and slot is None:
                continue
            key = gemini_artifact_cache_key(target, row["Id"], kind, loc, slot)
            output.append((asset, key))
            cached = _gemini_artifact_cache.get(key)
            if not cached or now - cached[0] >= (GEMINI_ARTIFACT_RECHECK if cached[1] else GEMINI_ARTIFACT_RETRY):
                queue[kind][key] = (key, loc, slot)
        if assets:
            row["GeminiGeneratedArtifacts"] = assets

    for kind, candidates in queue.items():
        # Stable sort preserves newest-first order for previously unseen replies.
        batch = sorted(candidates.values(), key=lambda t: _gemini_artifact_attempts.get(t[0], 0))
        _capture_gemini_batch(reader, target, passive, kind, batch[:GEMINI_ARTIFACT_BATCH])

    budget = GEMINI_ARTIFACT_LIMIT
    # Prioritize bytes not yet handed off, even if the sum exceeds the batch limit.
    for asset, key in sorted(output, key=lambda pair: _gemini_artifact_output.get(pair[1], 0)):
        value = _gemini_artifact_cache.get(key, (None, None))[1]
        if not value or len(value[1]) > budget:
            continue
        ext, content, is_preview = value
        name = asset["Name"]
        if asset["Kind"] == "image":
            name += ("（图片预览）" if is_preview else "") + ext
        elif Path(name).suffix.lower() != ext:
            name = Path(name).stem + ext
        asset.update(Name=name, Data=base64.b64encode(content).decode("ascii"))
        _gemini_artifact_output[key] = time.monotonic()
        budget -= len(content)


def gemini_artifact_cache_key(target, reply, kind, locator, slot):
    identity = sha256(locator.encode()).hexdigest() if locator else f"image-slot:{slot}"
    return (target, reply, kind, identity)


def snapshot(reader, model, target, passive_daily=False):
    check_target(model, target)
    observed = reader.extract_passive(target) if passive_daily else reader.extract(target)
    if isinstance(observed.get("attachmentDiagnostics"), dict):
        connection = getattr(reader, "reader", reader)
        observed["attachmentDiagnostics"]["RenderingMode"] = getattr(connection, "rendering_mode", None)
        observed["attachmentDiagnostics"]["RenderingCleanupFailed"] = getattr(connection, "rendering_cleanup_failed", False)
    return normalize_snapshot(observed, model, target, reader=reader, passive=passive_daily)


def normalize_snapshot(observed, model, target, reader=None, passive=False):
    from hashlib import sha256
    if observed.get("url") != target:
        return {"Thread": target, "State": "等待原生会话登录或地址核对", "Messages": []}
    if not observed.get("recognized"):
        return {"Thread": target, "State": "等待原生会话历史载入或消息识别", "Messages": [],
                "PageEpoch": observed.get("pageEpoch"), "AttachmentDiagnostics": observed.get("attachmentDiagnostics")}
    deepseek_evidence = deepseek_receipt_evidence(observed) if model == "DeepSeek" else None
    occurrences = defaultdict(int)
    result = []
    for i, original in enumerate(observed.get("output", [])):
        n = dict(original)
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
    tail = result[-1]["Id"] if result else None
    conflicts = set()
    if model == "Gemini" and len({n["Id"] for n in result}) != len(result):
        # The history scroller can render overlapping copies of the same native turns.
        # Never choose between conflicting user instructions or attach an orphaned reply.
        unique = {}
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
    history_tail_safe = False
    if model == "Gemini":
        # A partially parsed page may still contain useful historical answers,
        # but only an intact last native turn can be advertised as up to date.
        last_user = next((m for m in reversed(result) if m["Author"] == "用户"), None)
        ordinal = observed.get("historyTailOrdinal")
        unsafe = observed.get("receiptUnsafeThrough")
        history_tail_safe = bool(last_user and not conflicts and result[-1]["Id"] == tail
                                 and type(ordinal) is int and ordinal >= 0
                                 and last_user.get("ReceiptOrdinal") == ordinal
                                 and type(unsafe) is int and unsafe < ordinal)
        collect_gemini_artifacts(result, reader, target, passive)
    return {"Thread": target, "State": "生成中" if observed.get("active") else "已同步", "Messages": result,
            "HistoryTailSafe": history_tail_safe,
            "AttachmentDiagnostics": observed.get("attachmentDiagnostics"),
            "ObservationOnly": observed.get("observationOnly", False),
            "GenerationProgress": observed.get("generation"),
            "NativeClicks": observed.get("nativeClicks", []),
            "ReceiptHistorySafe": observed.get("receiptHistorySafe", False),
            "ReceiptUnsafeThrough": observed.get("receiptUnsafeThrough"), "PageEpoch": observed.get("pageEpoch"),
            **({"DeepSeekReceiptEvidence": deepseek_evidence} if deepseek_evidence is not None else {})}


def _session_address_paths(config, profile, executable):
    """Derive pipe address and key path without touching the filesystem."""
    from hashlib import sha256
    identity = [os.path.normcase(os.path.realpath(p)) for p in (config, profile, executable)]
    root = Path(os.environ["LOCALAPPDATA"]) / "DailyWorkDesk" / "GeminiSession"
    # Keep the standalone approved extension pipe. The CDP broker also owns the shared daily
    # route: its pre-dispatch tab selection runs before it can hot-load the background sender.
    protocol = "actions-task-tabs-v4-bound-bots"
    digest = sha256(json.dumps([protocol, str(root), *identity]).encode()).hexdigest()[:32]
    return "\\\\.\\pipe\\DailyWorkDesk-Gemini-" + digest, root / (digest + ".key")


def session_address(config, profile, executable):
    """Demand-start path: derive the address and create/load the local session key."""
    address, key_path = _session_address_paths(config, profile, executable)
    root = key_path.parent
    root.mkdir(parents=True, exist_ok=True)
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
    return address, key


def readonly_session_address(config, profile, executable):
    """Read-only path: derive the address and load an existing key only.

    Never creates a directory, key file or temporary file. A missing or invalid
    key is reported as (None, None), which the caller maps to "absent".
    """
    try:
        address, key_path = _session_address_paths(config, profile, executable)
        key = key_path.read_bytes()
    except (OSError, ValueError, KeyError):
        return None, None
    if len(key) != 32:
        return None, None
    return address, key


def connect_browser_session(config, profile, exe):
    from multiprocessing.connection import Client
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
    return client


def readonly_version_probe(config, profile, executable):
    """Read-only backend version health check.

    Connects only to an already-running local backend pipe. It never calls
    connect_browser_session (which may spawn a --gemini-session), never starts a
    new background process and never opens or navigates Chrome. All waits are
    bounded, so a busy serialized listener yields "busy" rather than hanging.

    Returns {"Status": "ok"|"busy"|"absent", "ModuleHash": <str|None>}.
    "busy"/"absent" mean no trustworthy handshake was obtained this instant;
    they are deliberately distinct from a genuine version mismatch.
    """
    from multiprocessing.connection import Client
    result = {"Status": "absent", "ModuleHash": None}
    address, key = readonly_session_address(config, profile, executable)
    if address is None or key is None:
        return result
    client = None
    try:
        # Direct pipe client: no demand-start, no Popen, no Chrome.
        try:
            client = Client(address, family="AF_PIPE", authkey=key)
        except FileNotFoundError:
            result["Status"] = "absent"
            return result
        except OSError:
            # Pipe exists but is not accepting this instant (listener busy).
            result["Status"] = "busy"
            return result
        try:
            client.send_bytes(json.dumps({"kind": "version-probe"}).encode())
        except (OSError, EOFError):
            result["Status"] = "busy"
            return result
        if not client.poll(3):
            result["Status"] = "busy"
            return result
        try:
            reply = json.loads(client.recv_bytes(4096))
        except (OSError, EOFError, ValueError):
            result["Status"] = "busy"
            return result
        result["Status"] = "ok"
        hash_value = reply.get("ModuleHash")
        result["ModuleHash"] = hash_value if isinstance(hash_value, str) else None
        return result
    finally:
        if client is not None:
            try: client.close()
            except Exception: pass


def persistent_gemini(config, profile, request):
    with connect_browser_session(config, profile, request["executable"]) as client:
        kind, item = ("history" if request.get("historyOnly") else "observe"), "-"
        if request.get("openDaily"):
            kind = "open-daily"
            if request.get("singletonCount") is not None:
                item = "singleton-" + str(request["singletonCount"])
            elif request.get("verifyDailyOpen"):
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
        reply, status = message["reply"], message["status"]
        if not reply or (not reply.get("UploadObservation") and not reply.get("Messages")):
            waiting = registered_upload_reply(request, status, "connection-unavailable")
            if reply is None:
                reply = waiting
            elif waiting:
                reply["UploadObservation"] = waiting["UploadObservation"]
        return reply, status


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


def shared_gemini_page(profile, target, endpoint, tracking_directory, consolidate=True):
    from hashlib import sha256
    host = urlsplit(endpoint).netloc
    pages = [p for p in local_debug_json(host, "/json/list") if p.get("type") == "page"]
    exact = [p for p in pages if same_gemini_conversation(p.get("url", ""), target)]
    if consolidate and len(exact) > 1:
        consolidate_restored_tabs(profile, target, exact)
        pages = [p for p in local_debug_json(host, "/json/list") if p.get("type") == "page"]
        exact = [p for p in pages if same_gemini_conversation(p.get("url", ""), target)]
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
                if p.get("type") == "page" and
                (same_gemini_conversation(p.get("url", ""), target) if model == "Gemini" else
                 p.get("url") in (target, target + "/"))]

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


GEMINI_FIXED_REFUSAL_PATTERN = (
    r"(?:我是(?:一个)?语言模型[，,]这超出了我的设计用途|"
    r"我只是(?:一个)?语言模型[，,]不具备这方面的信息或能力[，,]因此没法帮到你|"
    r"身为(?:一个)?语言模型[，,]我没办法提供这方面的帮助|"
    r"由于程序代码的局限[，,]我没法办到)[。.！!]?"
)
GEMINI_FIXED_REFUSAL = re.compile(GEMINI_FIXED_REFUSAL_PATTERN)


GEMINI_RECOVERY_VIEW = "async () => {" + GEMINI_FORM + """
    const visible=n=>n && n.getClientRects().length && !n.closest('[hidden],[aria-hidden=true]') &&
        !['hidden','collapse'].includes(getComputedStyle(n).visibility);
    const last=[...document.querySelectorAll('.conversation-container')].filter(visible).at(-1);
    const query=last?.querySelector('user-query .query-text');
    const response=last?.querySelector('model-response,dual-model-response');
    const busy='pending-request,[data-is-streaming=true],[data-streaming=true],[aria-busy=true]';
    const pending=[...document.querySelectorAll('pending-request')].some(visible);
    const active=streaming || !!response?.closest(busy) || [...(response?.querySelectorAll(busy)||[])].some(visible);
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
    const hasMedia=[...(response?.querySelectorAll('message-content img,.markdown img,video,audio,canvas,generated-image')||[])].some(visible);
    const actions=response?.tagName==='DUAL-MODEL-RESPONSE'
        ? [...response.querySelectorAll('response-selection-panel')].filter(visible)
            .filter(panel=>[...panel.querySelectorAll('button.select-button')].some(button=>visible(button) && !button.disabled)).length===2
        : [...(response?.querySelectorAll('response-footer,message-actions,.response-footer,[data-testid="response-actions"]')||[])].some(visible);
    const hasAnswer=answers.length>0;
    const complete=hasAnswer && actions && !active && !pending;
    const refused=[...(response?.querySelectorAll('response-error,[role=alert],[data-test-id*="response-error"]')||[])].some(n=>
        visible(n) && /^(?:无法(?:生成|显示|提供)(?:此|该)?(?:回复|回答)|Unable to (?:generate|display|provide) (?:a |this |the )?response)(?:[。.!！]|$)/i.test(n.innerText.trim()));
    const turn=visible(query) && !query.closest('pending-request') && /^[a-f0-9]{8,64}$/i.test(last.id) ? last.id : null;
    const nativeAnswers=[...(last?.querySelectorAll('[id^="model-response-message-contentr_"]')||[])].filter(visible);
    const answerId=nativeAnswers.length===1 ? nativeAnswers[0].id.slice('model-response-message-content'.length) : null;
    const fixedRefusal=answers.length===1 &&
        new RegExp(""" + json.dumps("^" + GEMINI_FIXED_REFUSAL_PATTERN + "$") + """).test(answers[0].replace(/\s+/g,''));
    const message=JSON.stringify([turn,query?.innerText||'',answers,thinking]);
    const hash=Array.from(new Uint8Array(await crypto.subtle.digest('SHA-256',new TextEncoder().encode(message))));
    const blocked=[...document.querySelectorAll('[role=dialog],[role=menu]')].some(visible);
    const files=[...form.querySelectorAll('input[type=file]')].some(n=>n.files?.length);
    const hasDraft=!!editor && (!!editor.innerText.trim() || chips.length>0 || files);
    return {turn,answerId,active,hasAnswer,hasThinking:thinking.length>0,hasMedia,complete,refused,fixedRefusal,hash,hasDraft,
        safe:!!editor && !hasDraft && !pending && !blocked};
}"""


def chrome_browser_command(endpoint, method, params):
    import websocket
    try:
        ws = websocket.create_connection(endpoint, timeout=approval_timeout, suppress_origin=True, http_no_proxy=["127.0.0.1"])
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


def reopen_faulted_gemini_tab(reader, profile, target, page, state, tabs, tracking_directory, consolidate=True):
    endpoint = profile_debug_endpoint(profile)
    if endpoint != reader.debug_endpoint:
        return "专用 Chrome 连接已变化，等待重新核对", False
    host = urlsplit(endpoint).netloc

    def pages():
        return [p for p in local_debug_json(host, "/json/list") if p.get("type") == "page"]

    current = pages()
    if [p["id"] for p in current if p.get("url") in (target, target + "/")] != [page["id"]]:
        return "Gemini 标签已变化，等待重新核对", False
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
            return "自动重连前原页状态已变化，等待核对", False
        reopened = shared_gemini_page(profile, target, endpoint, tracking_directory, consolidate=consolidate)
        reader.close()  # Next broker request reconnects the Playwright process to the same Chrome profile.
        return ("已自动重开 Gemini 原对话，等待核对历史和回执" if reopened else
                "已关闭故障标签，等待已请求的 Gemini 原页载入"), True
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


def direct_has_claim(direct):
    return bool(direct and any(direct.get(field) is not None
                               for field in ("Anchor", "ClaimedAt", "ClickNativeId", "QuestionId")))


def expired_direct_receipt_only(request):
    direct = request.get("direct") or {}
    deadline = direct.get("SendDeadlineMilliseconds")
    return not direct.get("QuestionId") and isinstance(deadline, int) and time.time() * 1000 >= deadline


def fresh_gemini_write(request):
    if (request.get("historyOnly") or request.get("observeRegisteredUpload") or
            request.get("applyModel") or request.get("deferSidecar") or request.get("uploadPreflightCode")):
        return False
    direct = request.get("direct")
    if direct:
        return not direct_has_claim(direct) and not expired_direct_receipt_only(request)
    return bool((request.get("pending") or {}).get("BatchId"))


def current_gemini_send(request):
    # Composer replacement is independent of authorization to start a browser.
    return request.get("sendCurrentOnly") is True and fresh_gemini_write(request)


def delivery_boundary(page):
    if page.get("ComposerOnly"):
        return "current"
    return next((row["Id"] for row in reversed(page["Messages"]) if row["Author"] == "用户"), None)


def claim_boundary(boundary, attempt):
    return "current:" + attempt if boundary == "current" else boundary


def daily_history_checkpoint(request, key):
    return gemini_recovery_markers(request, ["daily:" + key])[0].with_suffix(".history")



def fixed_gemini_refusal(request, page):
    if (not page or page.get("Thread") != request["target"] or page.get("State") != "已同步"
            or request.get("pending") or request.get("applyModel")):
        return None
    pair = (page.get("Messages") or [])[-2:]
    if len(pair) != 2:
        return None
    question, answer = pair
    q, a = question.get("Id", ""), answer.get("Id", "")
    direct = request.get("direct")
    if direct and (page.get("DirectQuestion") or direct.get("QuestionId")) != q:
        return None
    if (question.get("Author") == "用户" and answer.get("Author") == "Gemini" and
            re.fullmatch(r"用户:[a-fA-F0-9]{8,64}", q) and answer.get("QuestionId") == q and
            re.fullmatch(r"Gemini:r_[a-fA-F0-9]{8,64}", a) and
            GEMINI_FIXED_REFUSAL.fullmatch("".join((answer.get("Text") or "").split()))):
        return q, a
    return None


def fixed_refusal_recovery_key(question_id):
    # Keep the existing daily refusal checkpoint across upgrades and Chrome routes.
    return "daily:refusal:" + question_id



def fixed_refusal_reopen_marker(request, browser):
    return gemini_recovery_markers(request, ["fixed-refusal-reopen:" + browser])[0].with_suffix(".pending")


def daily_history_gate(request, page):
    if current_gemini_send(request):
        return None
    key = daily_recovery_item(request)
    if not key or not request.get("preferDaily"):
        return None
    checkpoint = daily_history_checkpoint(request, key)
    if not checkpoint.exists():
        return None
    direct = request.get("direct")
    if direct_has_claim(direct):
        return None  # The existing claim handler only reconciles the original receipt.
    anchor = checkpoint.read_text(encoding="utf-8")
    rows = [row for row in page["Messages"] if row["Author"] == "用户"]
    if (page.get("State") != "已同步" or not page.get("ReceiptHistorySafe") or not rows
            or (anchor and anchor not in [r["Id"] for r in rows])):
        return "重连后等待核对原页历史与附件"
    if not anchor and (direct or not request.get("recentUnverifiedReturn")):
        # A control reconnect may leave only an empty checkpoint. The normal
        # preflight and atomic claim still verify the latest native anchor.
        return None
    start = next((i for i, row in enumerate(rows) if row["Id"] == anchor), 0)
    ordinal = rows[start].get("ReceiptOrdinal")
    unsafe = page.get("ReceiptUnsafeThrough")
    if not isinstance(ordinal, int) or not isinstance(unsafe, int) or unsafe >= ordinal:
        return "重连后原页历史尚有未识别的消息，等待核对"
    owners = request.get("recoveryRequestIds") or {}
    returns = request.get("recoveryReturnIds") or {}
    if any(r["Id"] not in owners and r["Id"] not in returns for r in rows[start + bool(anchor):]):
        return "重连后原页有尚未归属的原生编号，等待核对回执"
    return None


def daily_recovery_probe(key):
    # Capture answer progress and verify ownership of any draft before touching this tab.
    return ("async () => {" + GEMINI_FORM + GEMINI_OWNED_DRAFT + NATIVE_CLICK_WAIT +
            "const state=await (" + GEMINI_RECOVERY_VIEW + ")();const key=" + json.dumps(key) + ";" + """
        const inputs=[...document.querySelectorAll('input[type=file]')].filter(n=>n.files?.length);
        const prepared=owned && owned.key===key && owned.editor===editor && !owned.clicked && !owned.released &&
            owned.text===null && editor.innerText===owned.initialText && owned.selectedFiles===null && !chips.length && !inputs.length;
        const ours=(prepared || canResumeUpload(key)) && !owned.initialText.trim() &&
            attributableChips().length===chips.length && inputs.every(n=>[...n.files].every(
                f=>owned.expectedFiles.some(([name,size])=>name===f.name && size===f.size)));
        const busy=streaming || state.active;
        const overlays=[...document.querySelectorAll('[role=dialog],[role=menu]')].filter(n=>
            n.getClientRects().length && !n.closest('[hidden],[aria-hidden=true]') &&
            getComputedStyle(n).visibility==='visible');
        const fileActions=[...document.querySelectorAll('[role=menuitem]')].filter(n=>n.getClientRects().length &&
            [n.innerText,n.getAttribute('aria-label')].some(s=>/^(上传文件|Upload files?)(?:[。.].*)?$/i.test((s||'').trim())));
        const uploadMenu=ours && fileActions.length===1 && overlays.length>0 &&
            overlays.every(n=>n.getAttribute('role')==='menu' && n.contains(fileActions[0]));
        const modal=overlays.length>0 && !uploadMenu;
        const pendingClick=priorNativeClickPending();
        const emptyComposer=!!editor && !state.hasDraft && !modal && !inputs.length;
        return {epoch:performance.timeOrigin,turn:state.turn,answerId:state.answerId,
            complete:state.complete,fixedRefusal:state.fixedRefusal,hash:state.hash,busy,modal,ours,
            safe:!busy && !pendingClick && !modal && !!editor && ((state.safe && !inputs.length) || ours),
            emptyStreaming:busy && emptyComposer && !pendingClick && !state.hasAnswer && !state.hasThinking && !state.hasMedia,
            pendingClick, hasDraft:state.hasDraft,
            overlays:overlays.map(n=>[n.tagName,n.getAttribute('role'),n.getAttribute('aria-label')||''].join('/').slice(0,70)),
            uploadMenu,previews:chips.map(chipName),
            progress:[...form.querySelectorAll('progress,[role=progressbar]')].map(n=>n.value ?? n.getAttribute('aria-valuenow'))};
    }""")


def daily_recovery_phase(request, reply, status):
    reason = (status or "").partition(" · ")[0].partition("；")[0]
    reported = DAILY_RECOVERY_STATUS.get(reason)
    if reported == GeminiRecoveryPhase.LEASE:
        return reported
    direct = request.get("direct") or {}
    writing = reply.get("GenerationProgress") or {}
    if reply.get("State") == "生成中" and writing.get("streaming", True):
        if (isinstance(direct.get("ReceiptAt"), int) and writing.get("turn") and
                direct.get("QuestionId") == "用户:" + writing["turn"] and
                writing.get("chars") == 0 and writing.get("thinkingChars") == 0 and not writing.get("footer")):
            return GeminiRecoveryPhase.EMPTY_GENERATION
        return GeminiRecoveryPhase.GENERATING
    if direct_has_claim(direct) and not (direct.get("QuestionId") or reply.get("DirectQuestion")):
        return GeminiRecoveryPhase.RECEIPT
    if (direct.get("QuestionId") and reply.get("DirectQuestion") == direct["QuestionId"] and
            not reply.get("DirectAnswer")):
        return GeminiRecoveryPhase.RESPONSE
    if reply.get("State") == "生成中":
        return GeminiRecoveryPhase.HISTORY
    return reported or DAILY_RECOVERY_STATUS.get(reply.get("State"))


def daily_reopen_marker(request):
    return gemini_recovery_markers(request, ["daily-reopen"])[0].with_suffix(".pending")


def pending_daily_reopen(request):
    return next((marker for marker in (fixed_refusal_reopen_marker(request, "daily"), daily_reopen_marker(request))
                 if marker.is_file()), None)


def resume_daily_reopen(channel, request):
    marker = pending_daily_reopen(request)
    if marker is None:
        return None
    target = request["target"]
    token = marker.read_text(encoding="ascii")
    if token:
        if not re.fullmatch(r"about:blank#dwd-[a-f0-9]{32}", token):
            return "原页恢复记录无法核对，请接管本工作绑定的唯一标签"
        selected = channel.select(target, require_current=True, keep_recovery_marker=True)
        tokens = re.findall(r"(?m)^- (\d+):[^\r\n]*\(" + re.escape(token) + r"\)[ \t\r]*$", channel.rows)
        if channel.match_count and tokens:
            return "恢复标签与原页同时存在，请核对本工作绑定的唯一标签"
        if not selected:
            if (channel.match_count or len(tokens) != 1 or not re.search(
                    r"(?m)^- " + tokens[0] + r": \(current\)", channel.rows)):
                return "等待接管本工作正在恢复的原标签，保留原生回执"
            code = ("async page=>{if(page.url()!==" + json.dumps(token) +
                    ")return 'DWD_MOVED';const destination=" + json.dumps(target) + ";"
                    "if(page.context().pages().some(p=>{const u=new URL(p.url());return !u.hash && "
                    "u.origin+u.pathname.replace(/\\/$/,'')===destination;}))return 'DWD_MOVED';"
                    "await page.goto(destination" +
                    ",{waitUntil:'commit',timeout:8000});return 'DWD_REOPENED';}")
            channel.reader.tool("browser_run_code_unsafe", {"code": code})
            if not channel.select(target, require_current=True, keep_recovery_marker=True):
                return "已请求恢复受管原标签，等待原页连接和历史加载"
    elif not channel.select(target, open_missing=True, restore_missing=True, require_current=True,
                            allow_visible_inventory=False, auto_foreground=False):
        return "已安排重开绑定原页，等待核对：" + channel.selection_status()
    marker.unlink(missing_ok=True)
    getattr(channel.reader, "fixed_refusal_reopens", {}).pop(target, None)
    return None


def reconnect_daily_if_stalled(reader, request, reply, status):
    if not request.get("preferDaily") or not request.get("autoReconnect") or expired_direct_receipt_only(request):
        return None
    phase = daily_recovery_phase(request, reply or {}, status)
    if phase == GeminiRecoveryPhase.GENERATING:
        getattr(reader, "daily_stalls", {}).pop((request["target"], daily_recovery_item(request)), None)
        return "Gemini 正在生成，继续观察绑定原页"
    if phase == GeminiRecoveryPhase.LEASE:
        return "等待绑定原页操作权；当前操作完成后重新核对"
    target = request["target"]
    if not hasattr(reader, "daily_unreadable"):
        reader.daily_unreadable = {}
    refusal = fixed_gemini_refusal(request, reply)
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
    reason = ("已核实送达，原页尚无输出" if phase == GeminiRecoveryPhase.EMPTY_GENERATION else
              status or ("等待" + phase.value if phase else ""))
    direct = request.get("direct") or {}
    recovery_aliases = ["daily:reply-read:" + direct["Id"]] if direct else []
    if phase is None and not refusal:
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
        if not channel.select(target, require_current=True):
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
        markers = gemini_recovery_markers(request, ["daily-control:" + key, "daily:" + key] + recovery_aliases)
        limit = request["autoReconnectLimit"]
        count, last = gemini_recovery_history(markers, limit)
        if count >= limit:
            return f"{detail} · 本轮控制连接已重试 {limit} 次，请打开本工作绑定的 Gemini 原页并核对连接"
        if last is not None and time.time() - last < interval:
            return detail + " · 等待重新核对绑定原页"
        if expired_direct_receipt_only(request):
            return detail + " · 等待重新核对绑定原页"
        for ticket in tickets:
            checkpoint = daily_history_checkpoint(request, ticket)
            checkpoint.parent.mkdir(parents=True, exist_ok=True)
            checkpoint.touch(exist_ok=True)
        if not record_gemini_recovery(markers[:1], count + 1):
            return detail + " · 等待重新核对绑定原页"
        # End just the MCP subprocess. The broker reattaches on its next request.
        # An unobservable page may be generating or may already have received the send.
        reader.close()
        return detail + " · 已断开控制连接，等待重新接入并核对原页历史和附件"
    reader.daily_unreadable.pop(connection_key, None)
    if refusal and (not state.get("complete") or not state.get("fixedRefusal") or
            ("用户:" + (state.get("turn") or ""), "Gemini:" + (state.get("answerId") or "")) != refusal):
        return None
    if (phase in (GeminiRecoveryPhase.RESPONSE, GeminiRecoveryPhase.EMPTY_GENERATION) and
            "用户:" + (state.get("turn") or "") != direct["QuestionId"]):
        stalls.pop(identity, None)
        return "已核实送达；原页当前为另一轮，继续按原生编号核对回复"
    stalled_stream = phase == GeminiRecoveryPhase.EMPTY_GENERATION and state.get("emptyStreaming")
    if not (state["safe"] and not state["busy"]) and not stalled_stream:
        stalls.pop(identity, None)
        if state["busy"]:
            return "Gemini 正在输出，保留日常 Chrome 原页"
        if state.get("pendingClick"):
            return "已点击发送，正在核对原页原生编号，保留绑定原页"
        return (reason + " · " + ("原页浮层 " + ",".join(state.get("overlays", [])) if state.get("modal") else "原页草稿或附件待核对") +
                "；本轮附件归属" + ("已确认" if state.get("ours") else "待确认") +
                "，可见预览 " + str(len(state.get("previews", []))))
    now = time.monotonic()
    prior = stalls.get(identity)
    if not refusal and (prior is None or prior[0] != state):
        claimed_at = direct.get("ClaimedAt")
        # A still unchanged anchor can start the receipt timer from the
        # on-disk click claim. Any later visible activity starts a fresh wait.
        if (prior is None and phase == GeminiRecoveryPhase.RECEIPT and direct.get("Anchor") and
                isinstance(claimed_at, int) and "用户:" + (state.get("turn") or "") == direct["Anchor"]):
            prior = state, now - max(0, time.time() - claimed_at)
            stalls[identity] = prior
        else:
            stalls[identity] = state, now
            return reason + " · 开始观察无进展时长"
    interval = request["autoReconnectIntervalSeconds"]
    if not refusal and now - prior[1] < interval:
        return (reason + " · 日常 Chrome 无进展 " + str(int(now-prior[1])) + "/" + str(interval) +
                " 秒，可见预览 " + str(len(state["previews"])))
    limit = request["autoReconnectLimit"]
    recovery_key = fixed_refusal_recovery_key(refusal[0]) if refusal else "daily:" + key
    keys = [recovery_key] if refusal else [recovery_key, "daily-control:" + key] + recovery_aliases
    markers = gemini_recovery_markers(request, keys)
    count, last = gemini_recovery_history(markers, limit)
    if refusal and count:
        return "本轮固定拒答已处理，保留原消息等待核对"
    if count >= limit:
        return "本轮日常 Chrome 自动重连已达 " + str(limit) + " 次，请用工作台打开绑定原页并核对已提交的消息"
    if last is not None and time.time() - last < interval:
        return "等待下一次重连核对（约 " + str(max(1, int(interval - (time.time() - last)))) + " 秒）"
    if expired_direct_receipt_only(request):
        return None
    try:
        inventory = daily_bound_tab_count(reader.profile, target)
    except ModelUnavailable:
        inventory = None  # Extension-only Chrome permits rebuilding the already managed tab.
    if inventory is not None and inventory != 1:
        return "无法确认日常 Chrome 中唯一的绑定原页，请从绑定对话打开原页并核对唯一标签"
    if not channel.select(target, require_current=True):
        return channel.selection_status()
    in_place = inventory is None
    token = "about:blank#dwd-" + uuid4().hex if in_place else ""
    checkpoint = daily_history_checkpoint(request, key)
    new_checkpoint = not refusal and not checkpoint.exists()
    if new_checkpoint:
        checkpoint.parent.mkdir(parents=True, exist_ok=True)
        checkpoint.write_text("用户:" + state["turn"] if state["turn"] else "", encoding="utf-8")
    # Recheck the exact Page immediately before closing; tab indices can change.
    action = ("await page.goto(" + json.dumps(token) + ",{waitUntil:'commit',timeout:8000});"
              "if(page.url()!==" + json.dumps(token) + ")return 'DWD_REOPEN_PENDING';await page.goto(" +
              json.dumps(target) + ",{waitUntil:'commit',timeout:8000});return 'DWD_REOPENED';"
              if in_place else "await page.close();return 'DWD_CLOSED';")
    code = ("async page=>{const boundUrl=new URL(page.url());if(boundUrl.username || boundUrl.password || "
            "boundUrl.search || boundUrl.hash || boundUrl.origin+boundUrl.pathname.replace(/\\/$/,'')!==" + json.dumps(target) +
            ")return 'DWD_CHANGED';" +
            "const matches=page.context().pages().filter(p=>{const u=new URL(p.url());return !u.hash && "
            "u.origin+u.pathname.replace(/\\/$/,'')===boundUrl.origin+boundUrl.pathname.replace(/\\/$/,'');});"
            "if(matches.length!==1 || matches[0]!==page)return 'DWD_CHANGED';" +
            "const v=await page.evaluate(" + probe + ");if(JSON.stringify(v)!==JSON.stringify(" +
            json.dumps(state, ensure_ascii=False) + "))return 'DWD_CHANGED';" + action + "}")
    reopen_marker = fixed_refusal_reopen_marker(request, "daily") if refusal else daily_reopen_marker(request)
    reopen_marker.parent.mkdir(parents=True, exist_ok=True)
    staged = reopen_marker.with_suffix("." + uuid4().hex)
    try:
        staged.write_text(token, encoding="ascii")
        staged.replace(reopen_marker)
    finally:
        staged.unlink(missing_ok=True)
    if not record_gemini_recovery(markers[:1], count + 1):
        reopen_marker.unlink(missing_ok=True)
        if new_checkpoint:
            checkpoint.unlink(missing_ok=True)
        return "等待核对本轮原页恢复记录"
    if refusal:
        if not hasattr(reader, "fixed_refusal_reopens"):
            reader.fixed_refusal_reopens = {}
        reader.fixed_refusal_reopens[target] = reopen_marker
    result = reader.tool("browser_run_code_unsafe", {"code": code}).split("### Ran", 1)[0]
    expected = '"DWD_REOPENED"' if in_place else '"DWD_CLOSED"'
    if expected not in result:
        if '"DWD_CHANGED"' in result:
            markers[0].with_suffix("." + str(count + 1)).unlink(missing_ok=True)
            reopen_marker.unlink(missing_ok=True)
            if new_checkpoint:
                checkpoint.unlink(missing_ok=True)
            if refusal:
                reader.fixed_refusal_reopens.pop(target, None)
            return "重连前原页状态已变化，重新核对"
        return "重连回执待核对，继续核对同一绑定原页"
    if not refusal and isinstance(state.get("epoch"), (int, float)):
        checkpoint.with_suffix(".closed").write_text(str(state["epoch"]), encoding="utf-8")
    if not in_place:
        reader.opened_bound_conversations.discard(target)
        getattr(reader, "daily_open_attempts", {}).pop(target, None)
    wait = resume_daily_reopen(channel, request)
    if wait:
        return wait
    stalls.pop(identity, None)
    action_label = "重建日常 Chrome 受管原页" if in_place else "重开日常 Chrome 绑定原对话"
    if refusal:
        return "识别到固定拒答，已" + action_label + "，原消息只做核对"
    return "已自动" + action_label + "，等待核对历史和附件（第 " + str(count+1) + "/" + str(limit) + " 次）"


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
    managed = request.get("requireManagedGeminiControl")
    if managed and (request.get("preferDaily") or request.get("managedRecoveryBlocked")):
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
                                            "附件上传失败，未点击发送", ATTACHMENT_PREVIEW_WAIT, LEGACY_ATTACHMENT_PREVIEW_WAIT))
    pre_send = bool((waiting_to_send or pending) and
                    (send_fault or status in ("等待命令行识别唯一绑定原页", "等待原页输入框就绪")))
    unconfirmed = bool(direct and direct.get("Anchor") and not direct_question and
                       status == "等待核对本轮原页消息")
    known_turns = request.get("recoveryRequestIds") or {}
    known_returns = request.get("recoveryReturnIds") or {}
    generating = reply.get("State") == "生成中" or status == "Gemini 正在生成上一条回复"
    refusal = fixed_gemini_refusal(request, reply)
    if not (refusal or pre_send or unconfirmed or direct_question or generating or known_turns or known_returns):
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
                        (not state["hasAnswer"] or state["refused"] or
                         (managed and state["active"] and (associated or returns or direct_question == native_question))) and
                        (associated or returns or direct_question == native_question or
                         (generating and (state["active"] or state["refused"]))))
        if refusal:
            if (not state["safe"] or not state["complete"] or state["active"] or not state.get("fixedRefusal") or
                    (native_question, "Gemini:" + (state.get("answerId") or "")) != refusal):
                observations.pop(observation_key, None)
                return None
            keys = [fixed_refusal_recovery_key(refusal[0])]
        elif pending_turn:
            if ((direct_question and direct_question != native_question) or
                    (not associated and not returns and not direct_question and
                     (request.get("recentUnverifiedReturn") or request.get("recentUnverifiedDirect")))):
                observations.pop(observation_key, None)
                return None
            if direct and direct_question == native_question:
                associated.add(direct["Id"])
            keys = ["turn:" + state["turn"]] + ["request:" + key for key in sorted(associated)]
            keys += ["return:" + key for key in returns]
        elif (pre_send or (unconfirmed and native_question == direct["Anchor"])) and not state["active"] and state["complete"]:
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
        if not managed and pre_send and not pending_turn and fallback_limit and count >= fallback_limit:
            return DAILY_FALLBACK_READY
        if not refusal and not (pending_turn and state["refused"]) and (
                previous is None or previous[0] != signature or now - previous[1] < interval):
            return None
        if refusal and count:
            return "本轮固定拒答已处理，保留原消息等待核对"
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
        if managed and pending_turn and (state["hasAnswer"] or state.get("hasMedia")) and not state["refused"]:
            reader.close()
            result = "\u5df2\u91cd\u8fde\u540e\u53f0\u63a7\u5236\uff0c\u4fdd\u7559\u539f\u9875\u90e8\u5206\u56de\u590d"
        elif preserve_draft:
            reader.close()
            result = "已关闭旧控制连接，保留原页草稿，等待重连核对"
        else:
            reopen_marker = fixed_refusal_reopen_marker(request, "dedicated") if refusal else None
            if reopen_marker:
                reopen_marker.touch(exist_ok=True)
            result, closed = reopen_faulted_gemini_tab(reader, profile, target, page, state, tabs,
                                                      request["trackingDirectory"], consolidate=not (refusal or managed))
        if refusal:
            if not closed:
                markers[0].with_suffix("." + str(number)).unlink(missing_ok=True)
                reopen_marker.unlink(missing_ok=True)
            return "识别到固定拒答 · " + result + " · 原消息只做核对"
        return result + "（第 " + str(number) + "/" + str(limit) + " 次）"
    except (TabNotObservable, OSError, ValueError, RuntimeError, subprocess.SubprocessError):
        return "Gemini 自动重连未完成，等待核对原页"


def background_attachment_delivery(request):
    pending = request.get("pending") or {}
    return not request.get("direct") and bool(pending.get("RegisteredUpload") and pending.get("Files"))


def background_gemini_request(request):
    return not (request.get("direct") or request.get("applyModel")) and (
        background_attachment_delivery(request) or request.get("observeRegisteredUpload") is True)


def registered_upload_observation(request, code, epoch=None):
    pending = request.get("pending") or {}
    batch = pending.get("BatchId") if pending.get("RegisteredUpload") else request.get("uploadPreflightBatchId")
    if batch and not request.get("direct"):
        return {"WorkId": request["workId"], "Target": request["target"], "BatchId": batch,
                "AttemptId": None, "PageEpoch": epoch, "Source": "browser", "Code": code}


def registered_upload_reply(request, status, code):
    observation = registered_upload_observation(request, code)
    if observation:
        return {"Thread": request["target"], "State": status or "等待核对绑定原页",
                "Messages": [], "UploadObservation": observation}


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
        reply = registered_upload_reply(request, status, "connection-unavailable")
    except TimeoutError as exc:
        status = browser_action_status(exc)
        reply = registered_upload_reply(request, status, "connection-unavailable")
    background = background_gemini_request(request)
    if not background and reply is None and status and status.startswith((UNCONFIRMED_BROWSER_ACTION, "网页操作超时")):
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
    waiting = BoundGeminiCommand(reader).harvest_native_clicks(request, reply)
    if waiting:
        status = "Gemini 原生编号已观察到，工作台回执写入待核对"
    managed = request.get("requireManagedGeminiControl")
    allow_recovery = not background and not (managed and
        (request.get("managedRecoveryBlocked") or request.get("preferDaily")))
    recovery = automatically_reconnect_gemini(reader, request, reply, status) if allow_recovery else None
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
    preflight_code = request.get("uploadPreflightCode")
    if preflight_code == "staged-attachment-invalid":
        status = "本机暂存附件未通过核验，等待核对原件"
        return registered_upload_reply(request, status, preflight_code), status
    # This gate also protects persistent brokers started before this upgrade.
    if is_default_chrome(profile) and not getattr(reader, "debug_endpoint", None) and not request.get("applyModel"):
        if getattr(reader, "awaiting_extension", True):
            finish = getattr(reader, "extension_result", None)
            if finish is None or finish(0) is None:
                pending = getattr(reader, "extension_attach_id", None) is not None
                status = MEMBER_APPROVAL_PENDING if pending else MEMBER_CONNECTION_REQUIRED
                return registered_upload_reply(request, status, "connection-unavailable"), status
    background = background_gemini_request(request)
    channel = BoundGeminiCommand(reader, background=True) if background else BoundGeminiCommand(reader)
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
    observer = GeminiSidecarReader(profile, reader.gemini_view_cursors,
                                  allow_window_fallback=not request.get("requireManagedGeminiControl"),
                                  preview_reader=channel)
    expired_receipt = expired_direct_receipt_only(request)
    receipt_only = direct is not None and (direct_has_claim(direct) or expired_receipt)
    writing = not receipt_only and bool(direct or request.get("pending"))
    current_only = writing and current_gemini_send(request)
    if writing and request.get("requireManagedGeminiControl"):
        endpoint = getattr(reader, "debug_endpoint", None)
        if endpoint and not is_default_chrome(profile):
            initial = bound_gemini_control(profile, target, endpoint)
            if initial is None and not request.get("managedRecoveryBlocked"):
                maintain_binding_singleton_cdp(profile, target, request["trackingDirectory"])
        handle = bound_gemini_control(profile, target, endpoint) if endpoint and not is_default_chrome(profile) else None
        if handle is None:
            status = "未核实绑定原页唯一后台句柄，保留待发送记录"
            return registered_upload_reply(request, status, "binding-control-unverified"), status
        reader.gemini_control_proof = handle
    else:
        reader.gemini_control_proof = None
    pages = []
    count = 0
    recovering_refusal = False
    if not background and getattr(reader, "debug_endpoint", None):
        host = urlsplit(reader.debug_endpoint).netloc
        pages = local_debug_json(host, "/json/list")
        matches = [p for p in pages if p.get("type") == "page" and p.get("url") in (target, target + "/")]
        refusal_reopen = fixed_refusal_reopen_marker(request, "dedicated")
        recovering_refusal = not current_only and refusal_reopen.exists()
        if recovering_refusal and not expired_receipt and not request.get("requireManagedGeminiControl"):
            if not matches:
                try:
                    shared_gemini_page(profile, target, reader.debug_endpoint, request["trackingDirectory"],
                                       consolidate=False)
                except (ModelUnavailable, TabNotObservable, RuntimeError, OSError, ValueError):
                    return None, "拒答后原页打开状态待核对"
                return None, "等待拒答后重开的绑定原页载入"
            writing = False
        if len(matches) > 1 and not expired_receipt and not recovering_refusal and not request.get("requireManagedGeminiControl"):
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
    if not background and is_default_chrome(profile) and not getattr(reader, "debug_endpoint", None):
        reopen_wait = resume_daily_reopen(channel, request)
        if reopen_wait:
            return {"Thread": target, "State": reopen_wait, "Messages": []}, reopen_wait
        if not writing:
            try:
                observed = snapshot(channel, "Gemini", target, passive_daily=True)
            except TabNotObservable as error:
                return {"Thread": target, "State": str(error), "Messages": []}, None
            if receipt_only:
                observed["ReceiptHistorySafe"] = False
            status = channel.direct(request, observed) if receipt_only else "已接入日常 Chrome 绑定原页"
            return observed, status
        if not channel.select(target):
            return {"Thread": target, "State": channel.selection_status(), "Messages": []}, None
    elif not background and (not writing or count > 1):
        try:
            source = (GeminiSidecarReader(profile, allow_window_fallback=False, preview_reader=channel)
                      if receipt_only and count == 1 else observer)
            reply = snapshot(source, "Gemini", target)
        except TabNotObservable as exc:
            state = str(exc) or "等待后台读取绑定的 Gemini 原对话"
            return {"Thread": target, "State": state, "Messages": []}, state
        if (count == 1 and not expired_receipt and recovering_refusal and
                reply.get("ReceiptHistorySafe") and reply.get("Messages")):
            refusal_reopen.unlink(missing_ok=True)
        if writing:
            return reply, "正在监听绑定对话；多个原页时等待确认投递标签"
        if receipt_only and count != 1:
            reply["ReceiptHistorySafe"] = False
        status = channel.direct(request, reply) if receipt_only else (
            "有用户消息待投递，Codex 回传排队" if request.get("deferSidecar") else
            "已接入绑定原页" if reply["State"] in ("已同步", "生成中") else reply["State"])
        return reply, status
    if not background and getattr(reader, "debug_endpoint", None):
        if count == 0:
            if request.get("requireManagedGeminiControl"):
                return registered_upload_reply(request, "后台句柄已失效，等待核对", "binding-control-unverified"), "后台句柄已失效"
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
        replace_pending_draft = composer in ("draft", "files") and bool(current_only or pending or
            (direct and direct.get("ReplaceDraftText") is True))
        if composer not in ("ready", "owned") and not replace_pending_draft:
            return None, {"generating": "Gemini 正在生成上一条回复", "draft": "原页有未发送草稿",
                          "files": "原页有待发送附件", "viewer": "Gemini 原页查看器已打开"}.get(composer, "等待原页输入框就绪")
        if not current_only:
            try:
                observed = snapshot(GeminiSidecarReader(profile), "Gemini", target)
            except TabNotObservable:
                return None, "等待后台读取绑定的 Gemini 原对话"
            if observed["State"] != "已同步" or not observed["Messages"]:
                return observed, "等待原页空闲"
    dedicated_send = (not background and writing and bool(getattr(reader, "debug_endpoint", None)) and
                      not is_default_chrome(profile))
    stage = "检查绑定标签"
    try:
        if not background and not channel.select(target):
            if dedicated_send:
                raise BrowserActionError(UNCONFIRMED_BROWSER_ACTION + " · 连接内未识别唯一绑定原页")
            if getattr(reader, "debug_endpoint", None):
                return None, "等待命令行识别唯一绑定原页"
            return None, "等待将绑定原标签移入绿色 DailyWorkDesk Gemini · 原页 组"
        composer_only = current_only and not request.get("dailyFallbackAnchor")
        stage = "读取本轮输入区" if composer_only else "读取发送前历史"
        def inspect_target():
            return channel.composer_snapshot(target) if composer_only else snapshot(channel, "Gemini", target)
        reply = inspect_target()
        viewer = None
        if (background and not reply.get("Messages") and (request.get("pending") or {}).get("RegisteredUpload") and
                (not composer_only or reply["State"] not in ("已同步", "生成中"))):
            viewer = channel.dismiss_bound_attachment_viewer(target)
            if viewer == "dismissed":
                reply = inspect_target()
    except TabNotObservable as exc:
        if not background:
            raise
        if exc.match_count == 0 and background_attachment_delivery(request) and is_default_chrome(profile):
            status, code = missing_daily_upload_page(profile, target)
            return registered_upload_reply(request, status, code), status
        return registered_upload_reply(request, str(exc), exc.observation_code), str(exc)
    except (RuntimeError, TimeoutError) as exc:
        if dedicated_send and browser_action_status(exc):
            raise GeminiSendPreflightError(stage, exc) from exc
        raise
    observation = registered_upload_observation(request, "observed", reply.get("PageEpoch"))
    if observation is not None:
        reply["UploadObservation"] = channel.upload_observation = observation
    try:
        history_wait = daily_history_gate(request, reply)
        if history_wait:
            channel.observe_upload("page-changed")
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
            channel.observe_upload("page-changed")
            return reply, "日常 Chrome 原页在发送前出现变化，保留消息待核对"
        if request.get("direct") or (request.get("pending") and reply["State"] == "已同步" and
                                     (reply["Messages"] or reply.get("ComposerOnly"))):
            status = channel.direct(request, reply) if request.get("direct") else channel.deliver(request, reply)
            if reply.get("ComposerOnly") and getattr(channel, "receipt_check_due", False) is True:
                reply["ReceiptCheckDue"] = True
            return reply, status
        if reply.get("ComposerOnly"):
            channel.observe_upload("composer-not-ready")
            return reply, "Gemini 正在生成，等待完成" if reply["State"] == "生成中" else reply["State"]
        if background:
            if not writing:
                return reply, "发送结果待核对，继续只读检查绑定原页"
            if not reply["Messages"] and viewer:
                channel.observe_upload("attachment-viewer-open")
                return reply, "Gemini 附件查看器已返回，等待原页历史恢复" if viewer == "dismissed" else "Gemini 附件查看器仍开着，等待核对返回控件"
            channel.observe_upload("composer-not-ready" if reply["Messages"] else "bound-history-unreadable")
            return reply, "等待原页空闲后核对附件投递" if reply["Messages"] else "等待核对原页历史及本轮发送锚点"
        return reply, "已接入绑定原页"
    except TabNotObservable as exc:
        if not background:
            raise
        if observation is not None and observation["Code"] != "receipt-pending":
            channel.observe_upload(exc.observation_code)
        return reply, str(exc)
    except ModelUnavailable as exc:
        channel.observe_upload("composer-not-ready")
        return reply, str(exc)
    except AttachmentUploadError as exc:
        if observation is not None and observation["Code"] in ("observed", "composer-not-ready"):
            channel.observe_upload("attachment-selection-unconfirmed")
        return reply, "附件上传失败，未点击发送 · " + str(exc)
    except (RuntimeError, KeyError, TypeError, ValueError, OSError, subprocess.SubprocessError) as exc:
        frames = [f for f in traceback.extract_tb(exc.__traceback__) if Path(f.filename).name.startswith("ConversationWebReader")]
        point = " / ".join(f.name + " " + str(f.lineno) for f in frames[-3:])
        browser_status = browser_action_status(exc)
        if browser_status:
            if observation is not None and observation["Code"] != "receipt-pending":
                channel.observe_upload("connection-unavailable")
            return reply, browser_status + " · " + point
        status = "原页操作待核对 · " + type(exc).__name__ + " · " + point
        if not background:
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
    if expired_direct_receipt_only(request) or background_gemini_request(request):
        return None
    direct = request.get("direct")
    if direct and not direct_has_claim(direct):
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
    if request.get("applyModel") or background_gemini_request(request) or fallback_send_request(request) is not None:
        return None, None
    channel = actions.BoundGeminiCommand(connection)
    reopen_wait = actions.resume_daily_reopen(channel, request)
    if reopen_wait:
        return None, None
    try:
        page = actions.snapshot(channel, "Gemini", request["target"], passive_daily=True)
    except actions.TabNotObservable:
        return None, None
    if not page.get("ReceiptHistorySafe") or not any(row["Id"] == anchor for row in page.get("Messages", [])):
        return None, None
    channel.harvest_native_clicks(request, page)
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
    # A reply from the already-linked fallback may trigger only refusal recovery;
    # do not turn a missing receipt here into a send attempt or generic retry.
    fallback = dict(request, preferDaily=True)
    refusal = actions.fixed_gemini_refusal(fallback, page)
    if refusal and refusal[0] != anchor and (request.get("direct") or
            refusal[0] in (request.get("recoveryReturnIds") or {}) or
            refusal[0] in (request.get("recoveryRequestIds") or {})):
        recovery = actions.automatically_reconnect_gemini(connection, fallback, page, status)
        if recovery:
            status = "日常 Chrome 后备 · " + recovery
    return page, status


def release_stalled_daily_picker(connection, request, status):
    ticket = request.get("direct")
    if not ticket or ticket.get("Anchor") or ticket.get("QuestionId") or "文件选择器占用" not in (status or ""):
        return False
    pending = subprocess.run([request["executable"], "--gemini-queue", request["workId"], request["target"]],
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


class DailyGeminiOpenPort:
    """Explicit navigation only. Reuse a verified current binding; creation
    requires positive profile-wide absence, never just absence inside the extension.
    """

    def __init__(self, connection, channel):
        self.connection = connection
        self.channel = channel

    @staticmethod
    def result(code, state):
        return {"Code": code, "State": state}

    def open(self, target):
        check_target("Gemini", target)
        try:
            if self.channel.select(target):
                return self.activate(target)
            if self.channel.match_count > 1:
                return self.result("duplicate-in-connection", "日常 Chrome 连接内有多个同一原对话，未开新页或关闭原页")
            try:
                count = daily_bound_tab_count(self.connection.profile, target, exhaustive=True)
            except (ModelUnavailable, OSError, TimeoutError):
                return self.result("profile-inventory-unavailable",
                                   "当前连接未找到原页，不能确认整浏览器没有该页；未新开，先从 Chrome 标签搜索复用原页")
            if count:
                if count > 1:
                    return self.result("duplicate-in-profile", "日常 Chrome 有多个同一原对话，未开新页或关闭原页")
                return self.result("existing-page-not-attached",
                                   "日常 Chrome 已有原页，尚未接入工作台连接；未新开")
            if not self.channel.select(target, open_missing=True, restore_missing=True):
                return self.result("open-unconfirmed", "已请求打开或正等待上次回执；未再开新页")
            return self.activate(target)
        except (BrowserActionError, TimeoutError):
            return self.result("page-action-unconfirmed", "日常 Chrome 原页操作回执未确认；未自动另开窗口")

    def activate(self, target):
        code = "async page=>{" + gemini_location_guard("page.url()", target) + "await page.bringToFront();}"
        self.connection.tool("browser_run_code_unsafe", {"code": code})
        return self.result("opened-existing-or-verified-absent", "已显示日常 Chrome 原对话")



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
        if request.get("singletonCount") is not None:
            if actions.pending_daily_reopen(request):
                state = "既有恢复回执待核对，未打开或关闭原页"
            elif channel.select_explicit(target, singleton_count=request["singletonCount"]):
                state = "已显示日常 Chrome 原对话" # Caller independently verifies unique inventory.
            else:
                state = channel.selection_status()
            return {"Thread": target, "State": state, "Messages": [], "DailyBackup": True}, state
        if actions.pending_daily_reopen(request):
            state = actions.resume_daily_reopen(channel, request) or "已恢复日常 Chrome 原对话"
            return {"Thread": target, "State": state, "Messages": [], "DailyBackup": True}, state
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
        opened = DailyGeminiOpenPort(connection, channel).open(target)
        state = opened["State"]
        return {"Thread": target, "State": state, "Messages": [], "DailyBackup": True,
                "OpenCode": opened["Code"]}, state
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


class DailyWorkSessionRecovery:
    """Starts a bound browser for a live write, never for a receipt or a passive read."""
    def __init__(self):
        self.launch_until = 0
        self.approval_attempted = {}
        self.attempted_tickets = {}

    def enabled(self, actions, request, kind):
        if kind == "reply" and fresh_gemini_write(request):
            return bool(request.get("autoReconnect"))
        direct = request.get("direct") or {}
        return (kind == "direct" and request.get("autoReconnect") and
                bool(direct.get("Id")) and not direct.get("QuestionId") and
                isinstance(direct.get("SendDeadlineMilliseconds"), int) and
                not actions.expired_direct_receipt_only(request) and
                not actions.direct_has_claim(direct))

    def open_if_absent(self, actions, profile, request, open_bound=True, provider="Gemini"):
        now = time.monotonic()
        work = request.get("providerWorkId", request["workId"])
        try:
            actions.check_browser(str(profile))
        except actions.BrowserNotRunning as exc:
            if str(exc) != DAILY_BROWSER_ABSENT:
                raise BrowserNotRunning("task-tab-browser-unverified") from exc
            if now < self.launch_until:
                raise BrowserNotRunning("task-tab-browser-starting")
            self.launch_until = now + 20
            check_target(provider, request["target"])
            args = [request["executable"], "--recover-absent-daily-chrome", work, request["target"]]
            if provider == "DeepSeek":
                args.extend(("--deepseek-ticket", request["recoveryTicket"]))
            elif open_bound:
                args.append("--open-bound")
            # The long-lived Chrome child may inherit the launcher's handles on Windows.
            # Never create a capture pipe here: the next poll verifies browser readiness.
            try:
                launched = subprocess.run(args, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                          stdin=subprocess.DEVNULL, timeout=8,
                                          creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            except (OSError, subprocess.TimeoutExpired):
                raise BrowserNotRunning("task-tab-browser-launch-unconfirmed") from None
            if launched.returncode != 0:
                raise BrowserNotRunning("task-tab-browser-launch-unconfirmed")
            raise BrowserNotRunning("task-tab-browser-starting · 已请求启动，待核对绑定原页")

    def can_request_approval(self, request):
        work = request["workId"]
        now = time.monotonic()
        self.approval_attempted = {k:v for k,v in self.approval_attempted.items() if v > now}
        direct = request["direct"]
        ticket, deadline = direct["Id"], direct["SendDeadlineMilliseconds"]
        now_ms = time.time() * 1000
        self.attempted_tickets = {k:v for k,v in self.attempted_tickets.items() if v > now_ms}
        if self.approval_attempted or ticket in self.attempted_tickets or deadline <= now_ms:
            return False
        self.approval_attempted[work] = now + 10 * 60
        self.attempted_tickets[ticket] = deadline
        return True

    def accepted(self, work):
        self.approval_attempted.pop(work, None)


class DailyTokenTabPort:
    """Uses the existing encrypted Playwright credential; only a private blank page may be navigated."""
    def __init__(self):
        self.path = Path(os.environ["LOCALAPPDATA"]) / "DailyWorkDesk" / "gemini-daily-chrome.dat"

    def credential(self, actions):
        try:
            with self.path.open("rb") as file:
                encrypted = file.read(8193)
        except FileNotFoundError:
            return None, None
        except OSError as exc:
            raise BrowserNotRunning("task-tab-token-unreadable") from exc
        if not 0 < len(encrypted) <= 8192:
            raise BrowserNotRunning("task-tab-token-unreadable")
        try:
            return sha256(encrypted).digest(), actions.read_daily_chrome_credential(encrypted)
        except (OSError, UnicodeError, ConfigurationError, actions.ConfigurationError) as exc:
            raise BrowserNotRunning("task-tab-token-unreadable") from exc

    @staticmethod
    def urls(connection):
        rows = connection.tool("browser_tabs", {"action": "list"})
        return re.findall(r"(?m)^- [0-9]+:[^\r\n]*\((\S+)\)[ \t\r]*$", rows)

    @staticmethod
    def prepare_owned_blank(connection, target):
        code = ("async p=>{const tabs=p.context().pages();"
                "if(tabs.length!==1||tabs[0]!==p||p.url()!=='about:blank')"
                "throw Error('Work tab changed');await p.goto(" + json.dumps(target) +
                ",{waitUntil:'commit',timeout:8000});}")
        connection.tool("browser_run_code_unsafe", {"code": code})

    def verify(self, connection, target, allow_prepare, provider="Gemini", before_prepare=None,
               scoped=False):
        check_target(provider, target)
        def same(url):
            if provider == "Gemini":
                return same_gemini_conversation(url, target)
            return url in (target, target + "/")
        urls = self.urls(connection)
        if scoped and provider == "Gemini" and sum(same(url) for url in urls) == 1:
            return True
        if len(urls) == 1 and same(urls[0]):
            return True
        if allow_prepare and urls == ["about:blank"] and not getattr(connection, "bound_prepared", False):
            if before_prepare is not None:
                before_prepare(target)
            connection.bound_prepared = True
            try:
                self.prepare_owned_blank(connection, target)
            except (RuntimeError, OSError, TimeoutError, ValueError):
                if not scoped or provider != "Gemini":
                    raise
                # Chrome may have committed the navigation before the tool timed out.
                # Only read the URL here. Never replay the navigation or a send.
                if sum(same(url) for url in self.urls(connection)) != 1:
                    raise BrowserNotRunning("task-tab-navigation-unconfirmed · 已请求打开原页，等待读取原链接")
                return True
            urls = self.urls(connection)
            if scoped and provider == "Gemini" and not any(same(url) for url in urls):
                for delay in (0.25, 0.5, 1):
                    time.sleep(delay)
                    urls = self.urls(connection)
                    if any(same(url) for url in urls):
                        break
            if scoped and provider == "Gemini" and sum(same(url) for url in urls) != 1:
                raise BrowserNotRunning("task-tab-navigation-unconfirmed · 已请求打开原页，等待读取原链接")
        if scoped and provider == "Gemini":
            return sum(same(url) for url in urls) == 1
        return len(urls) == 1 and same(urls[0])


def bot_scope(request):
    """Only the verified local session supplies an independent browser scope, never message text."""
    scope = request.get("botScope")
    if scope is not None and (not isinstance(scope, str) or not re.fullmatch(r"bot-[a-f0-9]{32}", scope)):
        raise ConfigurationError("invalid-bot-scope")
    return scope


class DailyTaskTabRouter:
    """One explicitly approved extension connection per work and exact URL."""

    FILE_NAME = "gemini-task-tabs.json"

    def __init__(self, config, profile):
        self.config, self.profile = config, profile
        self.connections = {}
        self.health = {}
        self.recovery = DailyWorkSessionRecovery()
        self.token_port = DailyTokenTabPort()
        self.token_retry = {}
        self.repair_due = {}

    def group_for(self, request):
        scope = bot_scope(request)
        if scope:
            return "DailyWorkDesk-" + scope
        path = Path(request["trackingDirectory"]).parent.parent / self.FILE_NAME
        try:
            with path.open("r", encoding="utf-8-sig") as file:
                groups = json.load(file)
        except FileNotFoundError:
            return None
        except (OSError, ValueError) as exc:
            raise ConfigurationError("task-tab-config-invalid") from exc
        if not isinstance(groups, dict) or any(
            not isinstance(name, str) or not name.startswith("DailyWorkDesk-") or
            not name[len("DailyWorkDesk-"):].strip() or len(name) > 80 or
            any(ord(ch) < 32 for ch in name) for name in groups.values()
        ) or len(set(groups.values())) != len(groups):
            raise ConfigurationError("task-tab-config-invalid")
        return groups.get(request["workId"])

    @staticmethod
    def tab_event(request, stage, count=None):
        path = gemini_recovery_markers(request, ["detached-tab:" + (bot_scope(request) or "primary")])[0]
        event = {"At":time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), "Stage":stage,
                 "Scope":bot_scope(request) or "primary", "Item":daily_recovery_item(request), "Closed":count}
        path.parent.mkdir(parents=True, exist_ok=True)
        with path.with_suffix(".tabs.jsonl").open("a", encoding="utf-8") as log:
            log.write(json.dumps(event, ensure_ascii=False) + "\n")

    def resolve(self, actions, request, group, explicit=False, repair=False, recover=False, start=False,
                provider="Gemini", before_prepare=None, repair_guard=None, rebuilt=False):
        work, target = bot_scope(request) or request["workId"], request["target"]
        check_target(provider, target)
        revision, token = self.token_port.credential(actions)
        scope = (group, target, revision)
        previous = self.connections.get(work)
        if previous is not None:
            old_scope, connection = previous
            if old_scope != scope or connection.process.poll() is not None:
                self.disconnect(work)
                previous = None
        if previous is None:
            if (provider == "Gemini" and request.get("detachedTabPolicy") and
                    self.preparation_in_progress(request)):
                raise BrowserNotRunning("task-tab-preparation-active · 本轮正文或附件正在准备，保留原页")
            if not token:
                raise BrowserNotRunning("task-tab-token-required · 请在工作台配置日常 Chrome 免重复授权")
            if not (start or explicit or recover):
                raise BrowserNotRunning("task-tab-token-idle · 等待工作请求建立连接")
            retry_key = (work, revision)
            if not explicit and time.monotonic() < self.token_retry.get(retry_key, 0):
                raise BrowserNotRunning("task-tab-token-retry-wait")
            if recover:
                self.recovery.open_if_absent(actions, self.profile, request, open_bound=False, provider=provider)
            if repair_guard is not None:
                repair_guard(target)
            self.token_retry[retry_key] = time.monotonic() + 60
            cfg = actions.daily_chrome_connector(self.config, token)
            connection = actions.Reader(cfg, str(self.profile), group, protect_member_reconnect=True)
            connection.debug_endpoint = None
            connection.token_connect_deadline = time.monotonic() + 50
            connection.cleaned_for_binding = repair_guard is not None
            self.connections[work] = (scope, connection)
        connection = self.connections[work][1]
        if connection.awaiting_extension:
            if connection.extension_attach_id is None:
                connection.initialize()
                connection.extension_attach_id = connection.start_call("tools/call",
                    {"name": "browser_tabs", "arguments": {"action": "list"}})
            try:
                connection.extension_result(8 if explicit or repair or start else 0.2)
            except (RuntimeError, OSError, TimeoutError) as exc:
                self.disconnect(work)
                raise BrowserNotRunning("task-tab-token-connection-unconfirmed") from exc
            if connection.awaiting_extension:
                if time.monotonic() >= connection.token_connect_deadline:
                    self.disconnect(work)
                    raise BrowserNotRunning("task-tab-token-connection-unconfirmed")
                raise BrowserNotRunning("task-tab-token-connecting")
        connection.initialize()
        can_prepare = not request.get("historyOnly") and not request.get("verifyDailyOpen") and bool(
            explicit or repair or start or recover)
        if provider == "Gemini" and request.get("detachedTabPolicy") and not request.get("reopenAfterClose"):
            # An observer must not silently turn a fresh blank into a duplicate original.
            can_prepare = can_prepare and repair_guard is not None
        if repair_guard is not None and not getattr(connection, "cleaned_for_binding", False):
            before_prepare = repair_guard
        if not self.token_port.verify(connection, target, can_prepare, provider=provider,
                                      before_prepare=before_prepare, scoped=provider == "Gemini"):
            if repair_guard is not None and not rebuilt and previous is not None:
                # Drop the stale transport first. Only the bound, now detached
                # original can be removed. No other page is closed or navigated.
                self.disconnect(work)
                self.token_retry.pop((work, revision), None)
                return self.resolve(actions, request, group, explicit=explicit, repair=repair, recover=recover,
                                    start=start, provider=provider, repair_guard=repair_guard, rebuilt=True)
            raise BrowserNotRunning("task-tab-scope-mismatch · 工作台标签未匹配唯一的绑定原页，未发送")
        if provider == "Gemini" and not getattr(connection, "target_logged", False) and "executable" in request:
            self.tab_event(request, "original-verified")
            connection.target_logged = True
        connection.bound_prepared = True
        self.recovery.accepted(work)
        return connection

    @staticmethod
    def preparation_in_progress(request):
        pending = request.get("pending") or {}
        return bool(request.get("activePreparation") or pending.get("UploadResume") is not None or
                    pending.get("UploadAttemptId") and not pending.get("UploadAttemptOutcome"))

    @staticmethod
    def may_replace(request, kind):
        if (request.get("replaceDetachedTab") is not True or not request.get("autoReconnect") or
                not request.get("preferDaily") or request.get("requireManagedGeminiControl") or
                any(request.get(k) for k in ("historyOnly", "verifyDailyOpen", "reopenAfterClose", "applyModel",
                    "observeRegisteredUpload", "managedRecoveryBlocked", "recentUnverifiedDirect",
                    "recentUnverifiedReturn", "deferSidecar", "uploadPreflightCode")) or
                request.get("singletonCount") is not None or expired_direct_receipt_only(request) or
                direct_has_claim(request.get("direct")) or DailyTaskTabRouter.preparation_in_progress(request)):
            return False
        if kind == "direct":
            return bool((request.get("direct") or {}).get("Id")) and fresh_gemini_write(request)
        if kind == "reply":
            return bool((request.get("pending") or {}).get("BatchId"))
        return kind in ("open-daily", "connect-daily-backup")

    def replacement_guard(self, request, kind, group, renew):
        if renew is None or not self.may_replace(request, kind):
            return None
        identity = (request["workId"], bot_scope(request), group, request["target"])
        def validate(target):
            fresh = renew()
            fresh_group = self.group_for(fresh) or "DailyWorkDesk-" + fresh["workId"]
            if (target != request["target"] or not self.may_replace(fresh, kind) or
                (fresh["workId"], bot_scope(fresh), fresh_group, fresh["target"]) != identity or
                daily_recovery_item(request) != daily_recovery_item(fresh)):
                raise BrowserNotRunning("task-tab-recovery-changed · 群、Bot、绑定或发送状态已变化")
            return fresh
        def clean(target):
            fresh = validate(target)
            now = time.monotonic()
            if now < self.repair_due.get(identity, 0):
                raise BrowserNotRunning("task-tab-recovery-wait · 原标签关闭状态待核对")
            self.repair_due[identity] = now + 10
            self.tab_event(fresh, "detached-check")
            try:
                closed = daily_tab_operation(self.profile, "Gemini", target, 22, require_idle=True,
                                             detached_group=group, discard_stale=current_gemini_send(fresh),
                                             binding=dict(exe=fresh["executable"], work=fresh["workId"], target=target,
                                                          bot=bot_scope(fresh), kind=kind,
                                                          item=(daily_recovery_item(fresh) or "-").split(":")[-1]))
            except (ModelUnavailable, OSError, ValueError, subprocess.TimeoutExpired) as exc:
                self.tab_event(fresh, "close-unconfirmed")
                detail = str(exc) if isinstance(exc, ModelUnavailable) else "原页关闭状态无法确认"
                raise BrowserNotRunning("task-tab-recovery-wait · " + detail) from exc
            self.tab_event(fresh, "closed" if closed else "no-detached-original", closed)
            validate(target)
            if closed:
                self.repair_due[identity] = time.monotonic() + max(10, request.get("autoReconnectIntervalSeconds",120))
            else:
                self.repair_due.pop(identity, None)
        return clean

    def disconnect(self, work):
        previous = self.connections.pop(work, None)
        if previous is not None:
            previous[1].close()

    def reconcile_operation_error(self, actions, work, exc):
        # Both providers retain a still-owned tab on page errors and reset only a failed connection.
        if not actions.daily_page_error(self.connections.get(work, (None, None))[1], actions, exc):
            self.disconnect(work)

    HEALTH_INTERVAL_SECONDS = 10 * 60

    def health_result(self, request, group, state):
        work, target = bot_scope(request) or request["workId"], request["target"]
        now = time.monotonic()
        existing = self.health.get(work)
        identity = (group, target, state)
        if existing is None or existing[0] != identity or now >= existing[1]:
            record = {"Group": group, "Target": target, "State": state,
                      "CheckedAt": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
                      "IntervalMinutes": self.HEALTH_INTERVAL_SECONDS // 60}
            self.health[work] = (identity, now + self.HEALTH_INTERVAL_SECONDS, record)
        return self.health[work][2]

    def read_history(self, actions, request, group, connection):
        # This path cannot select a tab, invoke a send action, or acknowledge an upload.
        # evaluate_bound also checks the exact URL and uniqueness inside the approved
        # context at the point of extraction. Other tabs are never navigated or closed.
        target = request["target"]
        channel = actions.BoundGeminiCommand(connection, background=True)
        try:
            result = actions.snapshot(channel, "Gemini", target, passive_daily=True)
        except actions.TabNotObservable as exc:
            status = "task-tab-scope-mismatch · " + (str(exc) or "无法确认唯一的绑定原页")
            result = {"Thread": target, "State": status, "Messages": []}
        success = result.get("State") in ("已同步", "生成中") and bool(result.get("Messages"))
        result.update(DailyBackup=True, ObservationOnly=True, ReceiptHistorySafe=False,
                      DailyTabHealth=self.health_result(request, group, "ready" if success else "task-tab-scope-mismatch"))
        return result, ("已核对绑定原页历史" if success else result["State"])

    @staticmethod
    def starts_bound_connection(actions, request, kind):
        if kind in ("open-daily", "model", "history"):
            return True
        if kind not in ("direct", "reply"):
            return False
        # A registered attachment may open its own primary connection, but may
        # never be handed off to another profile by the fallback sender.
        return fresh_gemini_write(request) or actions.fallback_send_request(request) is not None

    def dispatch(self, actions, request, group, kind, renew=None):
        target, work = request["target"], bot_scope(request) or request["workId"]
        explicit = kind == "connect-daily-backup"
        try:
            try:
                connection = self.resolve(actions, request, group, explicit=explicit, repair=kind == "open-daily",
                                          recover=self.recovery.enabled(actions, request, kind),
                                          start=self.starts_bound_connection(actions, request, kind),
                                          repair_guard=self.replacement_guard(request, kind, group, renew))
            except BrowserNotRunning as exc:
                previous = self.connections.get(work)
                if (kind not in ("observe", "history") or request.get("pending") or request.get("direct") or
                        not str(exc).startswith("task-tab-scope-mismatch") or not previous or
                        previous[0][:2] != (group, target)):
                    raise
                return self.read_history(actions, request, group, previous[1])
            if kind == "history":
                return self.read_history(actions, request, group, connection)
            health = self.health_result(request, group, "ready")
            if explicit:
                return {"Thread": target, "State": "已连接日常 Chrome 后备",
                        "Messages": [], "DailyBackup": True}, "已接管独立组内唯一绑定原页"
            if kind == "open-daily":
                channel = actions.BoundGeminiCommand(connection)
                if not channel.select(target):
                    raise BrowserNotRunning("task-tab-scope-mismatch · 原页已变化")
                opened = DailyGeminiOpenPort(connection, channel).activate(target)
                return {"Thread": target, "State": opened["State"], "Messages": [], "DailyBackup": True,
                        "OpenCode": opened["Code"]}, opened["State"]
            # resolve() verified one page inside this authorized work group, at the exact bound URL.
            # Scoped recovery never closes or opens tabs on an unverified result.
            reply, status = actions.use_daily_primary(connection, actions, {**request, "autoReconnect": False})
            if isinstance(reply, dict):
                reply["DailyTabHealth"] = health
            return reply, status
        except (BrowserNotRunning, actions.BrowserNotRunning) as exc:
            status = str(exc)
        except (RuntimeError, OSError, TimeoutError, ValueError) as exc:
            self.reconcile_operation_error(actions, work, exc)
            status = "task-tab-operation-unconfirmed · 未补发"
        reply = actions.registered_upload_reply(request, status, status.split(" · ", 1)[0])
        reply = reply or {"Thread": target, "State": status, "Messages": [], "DailyBackup": True}
        code = status.split(" · ", 1)[0]
        health_code = code if code.startswith("task-tab-token-") or code in ("task-tab-approval-required", "task-tab-approval-pending",
                                       "task-tab-scope-mismatch", "task-tab-recovery-wait", "task-tab-recovery-changed",
                                       "task-tab-browser-starting",
                                       "task-tab-browser-unverified", "task-tab-browser-launch-unconfirmed") else "unconfirmed"
        reply["DailyTabHealth"] = self.health_result(request, group, health_code)
        return reply, status


class GeminiUsageLane:
    """Read the authenticated usage screen in an isolated page. No work IDs or arbitrary URLs accepted."""
    URL = "https://gemini.google.com/usage"
    PAGE_SECONDS = 12
    REPLY_SECONDS = 32
    SAMPLE_SECONDS = .5
    # Scope is defined by the section heading, never by the position of the first number on the page.
    SAMPLE = r"""() => {
      if (location.origin !== 'https://gemini.google.com' || !/^\/usage\/?$/.test(location.pathname))
        return {status:'redirect'};
      const headings = [...document.querySelectorAll('strong,h2,h3,[role=heading]')]
        .filter(n => n.getClientRects().length);
      const current = /^(?:当前用量|当前使用量|目前用量|目前使用量|Current (?:usage|session)|5[- ]hour (?:usage|limit))$/i;
      const weekly = /^(?:每周限额|每週限額|Weekly (?:usage|limit|limits))$/i;
      function section(label, other) {
        const found = headings.filter(n => label.test(n.innerText.trim()));
        if (found.length !== 1) return null;
        let box = found[0], reading = null;
        for (let level = 0; level < 6 && box; ++level, box = box.parentElement) {
          if (headings.some(n => box.contains(n) && other.test(n.innerText.trim()))) break;
          const text = box.innerText.replace(/\s+/g,' ').trim();
          if (text.length > 320) break;
          const percentages = text.match(/\d+(?:[.,]\d+)?\s*[%％]/g) || [];
          if (!percentages.length) continue;
          if (percentages.length !== 1) break;
          const used = /(?:已使用|已用|已用量|Used)\s*[:：]?\s*\d+(?:[.,]\d+)?\s*[%％]|\d+(?:[.,]\d+)?\s*[%％]\s*(?:used|consumed)/i.test(text);
          const left = /(?:剩余|剩餘|Remaining)\s*[:：]?\s*\d+(?:[.,]\d+)?\s*[%％]|\d+(?:[.,]\d+)?\s*[%％]\s*(?:left|remaining)/i.test(text);
          if (used === left) break;
          const value = parseFloat(percentages[0].replace(',','.'));
          if (!Number.isFinite(value) || value < 0 || value > 100) break;
          const match = text.match(/(?:重置时间|重設時間|Resets?(?: at)?)\s*[:：]?\s*(?:今天\s*)?(\d{1,2}):([0-5]\d)(?:\s*([ap]m))?/i);
          let reset = null;
          if (match) {
            let hour = Number(match[1]);
            if (match[3]) hour = hour % 12 + (/pm/i.test(match[3]) ? 12 : 0);
            if (hour < 24) {
              const now = new Date(), next = new Date(now);
              next.setHours(hour,Number(match[2]),0,0);
              if (next <= now) next.setDate(next.getDate()+1);
              if (next - now <= 301 * 60000) reset = Math.floor(next.getTime()/1000);
            }
          }
          reading = {used:used ? value : 100-value, reset};
          if (reset !== null || label === weekly) return reading;
        }
        return reading;
      }
      const window = section(current,weekly), week = section(weekly,current);
      return window ? {status:'ok',used:window.used,reset:window.reset,weekly:week && week.used} : {status:'unavailable'};
    }"""

    def __init__(self, config, profile):
        from threading import Lock
        self.config, self.profile = config, profile
        self.reading = {scope: Lock() for scope in ("daily", "dedicated")}

    @staticmethod
    def reply(client, values):
        with client:
            try:
                client.send_bytes(json.dumps(values, allow_nan=False).encode())
            except (EOFError, OSError):
                pass  # The display went away.

    def offer(self, client, message):
        if set(message) != {"kind", "scope"} or message.get("scope") not in ("daily", "dedicated"):
            self.reply(client, {"status": "invalid"})
        elif not self.reading[message["scope"]].acquire(False):
            self.reply(client, {"status": "busy"})
        else:
            Thread(target=self.process, args=(client, message["scope"]), daemon=True,
                   name="gemini-account-usage").start()

    def process(self, client, scope):
        try:
            try:
                result = self.read(scope)
            except (BrowserNotRunning, ConfigurationError, MemberReconnectRequired):
                result = {"status": "connect"}
            except Exception:
                result = {"status": "unavailable"}
            self.reply(client, result)
        finally:
            self.reading[scope].release()

    @staticmethod
    def normalize(values):
        def percent(v):
            return type(v) in (int, float) and 0 <= v <= 100
        if not isinstance(values, dict) or values.get("status") != "ok" or not percent(values.get("used")):
            return {"status": "redirect" if isinstance(values, dict) and values.get("status") == "redirect"
                    else "unavailable"}
        reset, weekly = values.get("reset"), values.get("weekly")
        return {"status": "ok", "used": values["used"],
                "weekly": weekly if percent(weekly) else None,
                "reset": reset if type(reset) is int and time.time() < reset <= time.time()+301*60 else None}

    def read(self, scope):
        daily = scope == "daily"
        if daily:
            profile = str(Path(os.environ["LOCALAPPDATA"]) / "Google" / "Chrome" / "User Data")
            _, token = DailyTokenTabPort().credential(sys.modules[__name__])
            if not token:
                return {"status": "connect"}
            reader = Reader(daily_chrome_connector(self.config, token), profile, "DailyWorkDesk-用量",
                            protect_member_reconnect=True)
        else:
            if is_default_chrome(self.profile):
                return {"status": "connect"}
            try:
                endpoint = profile_debug_endpoint(self.profile)
            except (ValueError, OSError):
                return {"status": "connect"}
            cfg = connector(self.config, "Gemini")
            cfg["env"] = dict(cfg.get("env") or {}, PLAYWRIGHT_MCP_CDP_ENDPOINT=endpoint)
            reader = Reader(cfg, self.profile)
        try:
            reader.initialize()
            return self.read_page(reader, daily)
        finally:
            reader.close()

    def read_page(self, reader, daily):
        # The extension supplies a private blank page. On CDP create a background target with a
        # unique marker. Keep the Page reference across navigation, including during cleanup.
        code = r"""async initial => {
          const daily = __DAILY__, url = __URL__, context = initial.context();
          const marker = 'about:blank#dwd-usage-__NONCE__';
          let page, session, targetId, loginRedirect;
          try {
            if (daily) {
              if (initial.url() !== 'about:blank' || context.pages().length !== 1)
                return {status:'unavailable'};
              page = initial;
            } else {
              session = await context.browser().newBrowserCDPSession();
              targetId = (await session.send('Target.createTarget',{url:marker,background:true})).targetId;
              for (let i=0; i<30 && !page; ++i) {
                page = context.pages().find(p => p.url() === marker);
                if (!page) await initial.waitForTimeout(100);
              }
              if (!page) return {status:'unavailable'};
            }
            const end = Date.now() + __DEADLINE__;
            const response = await page.goto(url,{waitUntil:'commit',timeout:__DEADLINE__});
            if (response && /^https:\/\/accounts\.google\.com\//.test(response.url())) {
              loginRedirect = response.url();
              return {status:'redirect'};
            }
            let firstValueAt;
            while (Date.now() < end) {
              await page.waitForTimeout(__POLL__);
              if (page.url() !== url && page.url() !== url + '/') return {status:'redirect'};
              const sample = await page.evaluate(__SAMPLE__);
              if (sample.status === 'ok') {
                if (!firstValueAt) firstValueAt = Date.now();
                if (sample.reset || Date.now() - firstValueAt >= 2 * __POLL__) return sample;
              }
            }
            return {status:'unavailable'};
          } finally {
            if (page && !page.isClosed() && [url,url+'/',marker,'about:blank',loginRedirect].includes(page.url()))
              await page.close();
            if (session) {
              if (!page && targetId) {
                const info = (await session.send('Target.getTargetInfo',{targetId})).targetInfo;
                if (info.url === marker) await session.send('Target.closeTarget',{targetId});
              }
              await session.detach();
            }
          }
        }"""
        code = (code.replace("__DAILY__", json.dumps(daily)).replace("__URL__", json.dumps(self.URL))
                .replace("__NONCE__", uuid4().hex).replace("__DEADLINE__", str(self.PAGE_SECONDS * 1000))
                .replace("__POLL__", str(int(self.SAMPLE_SECONDS * 1000))).replace("__SAMPLE__", self.SAMPLE))
        raw = reader.tool("browser_run_code_unsafe", {"code": code}, timeout=self.PAGE_SECONDS + 8)
        return self.normalize(json.loads(raw.split("### Result", 1)[1].split("###", 1)[0].strip()))


class GptBillingReader(Reader):
    """Read only the organization containing the project authenticated by /v1/models."""
    PAGE_SECONDS = 30
    POLL_MS = 350

    @staticmethod
    def verify_profile(profile):
        # CIM enumeration can be cancelled even while Chrome is open. Confirm the
        # browser process, user data directory and Windows session before attaching.
        if not is_default_chrome(profile):
            raise BrowserNotRunning()
        try:
            import psutil
        except ImportError:
            return check_browser(profile)
        import ctypes

        def session(pid):
            value = ctypes.c_ulong()
            if not ctypes.windll.kernel32.ProcessIdToSessionId(pid, ctypes.byref(value)):
                raise OSError("session")
            return value.value

        current = session(os.getpid())
        for process in psutil.process_iter(["name"]):
            try:
                if (process.info["name"] or "").casefold() != "chrome.exe" or session(process.pid) != current:
                    continue
                args = process.cmdline()
                if not args or any(arg.startswith("--type=") or arg == "--user-data-dir" for arg in args):
                    continue
                paths = [arg.split("=", 1)[1] for arg in args if arg.casefold().startswith("--user-data-dir=")]
                if not paths or (len(paths) == 1 and is_default_chrome(paths[0])):
                    return
            except (psutil.Error, OSError):
                continue
        raise BrowserNotRunning()

    # Follow the platform's own project/settings link in the same authenticated document.
    # Only hashed project/organization IDs enter this routine. It returns no account
    # labels, project identifiers, page text or browser credentials.
    READ = r"""async page => {
      const proof = __PROOF__, end = Date.now() + __TIMEOUT__, poll = __POLL__;
      const base = 'https://platform.openai.com/settings/organization/';
      const target = base + 'billing/overview', section = proof.project ? 'projects' : 'general';
      const isAt = url => page.url() === url || page.url() === url + '/';
      const login = () => /^https:\/\/(?:auth\.openai\.com\/|platform\.openai\.com\/(?:login|signup)(?:[/?#]|$))/.test(page.url());
      if (page.url() !== 'about:blank' || page.context().pages().length !== 1) return {status:'busy'};
      try {
        await page.goto(target,{waitUntil:'commit',timeout:end-Date.now()});
        let previous, balance;
        while (Date.now() < end) {
          await page.waitForTimeout(poll);
          if (login()) return {status:'login'};
          if (!isAt(target)) return {status:'permission'};
          const result = await page.evaluate(() => {
            const labels = /^(?:API credit balance|Credit balance|API 额度余额|API 积分余额|API 余额|额度余额|可用额度)$/i;
            const nodes = [...document.querySelectorAll('span,div,strong,h1,h2,h3,p')].filter(n=>
              !n.children.length && n.getClientRects().length && labels.test(n.innerText.trim()));
            if (nodes.length !== 1) return null;
            const money = /^(?:-?(?:US)?\$-?)\s*(?:[0-9]{1,3}(?:,[0-9]{3})+|[0-9]+)(?:\.[0-9]{1,8})?$/;
            const number = value => value.replace(/US|\$|,|\s/g,'');
            let box = nodes[0];
            for (let i=0;i<4 && box.parentElement;i++) {
              box=box.parentElement;
              const lines=box.innerText.split(/\n/).map(s=>s.trim()).filter(Boolean);
              if (!labels.test(lines[0]) || box.innerText.length>450) break;
              if (lines.length<2) continue;
              if (!money.test(lines[1]) || lines.filter(line=>money.test(line)).length!==1) break;
              const value={status:'ok',usd:number(lines[1])};
              const next=(lines[2]||'').match(/^下一笔到期额度[：:]\s*((?:US)?\$[\d,.]+)[，,]\s*到期日期为\s*(\d{4})年(\d{1,2})月(\d{1,2})日/);
              if (next && money.test(next[1])) {
                value.expires = next[2]+'-'+next[3].padStart(2,'0')+'-'+next[4].padStart(2,'0');
                value.expiringUsd = number(next[1]);
              }
              return value;
            }
            return null;
          });
          if (result && JSON.stringify(result)===previous) {balance=result;break;}
          previous=JSON.stringify(result);
        }
        if (!balance || !isAt(target)) return {status:'unavailable'};
        const doc = await page.evaluateHandle(()=>document);
        const link = page.locator('a[href="/settings/organization/'+section+'"]:visible');
        if (await link.count() !== 1 || await link.evaluate(a=>a.href) !== base+section) return {status:'permission'};
        await link.click({timeout:Math.max(1,end-Date.now())});
        let sawIds = false;
        while (Date.now() < end) {
          await page.waitForTimeout(poll);
          if (login()) return {status:'login'};
          if (isAt(target)) continue;
          if (!isAt(base+section) || !await doc.evaluate(d=>d===document).catch(()=>false)) return {status:'mismatch'};
          const status = await page.evaluate(async proof => {
            const project = !!proof.project;
            const fields = [];
            if (project) {
              for (const table of document.querySelectorAll('table')) {
                const ids = [...table.querySelectorAll('thead th')].filter(h=>
                  /^(?:ID|Project ID|项目\s*ID|项目编号)$/i.test(h.innerText.trim()) && h.getClientRects().length);
                if (ids.length !== 1) continue;
                for (const body of table.tBodies)
                  for (const row of body.rows) {
                    const cell = row.cells[ids[0].cellIndex];
                    if (cell && cell.colSpan === 1 && cell.querySelector('button')) fields.push(cell);
                  }
              }
            } else {
              for (const field of document.querySelectorAll('input[readonly],input[disabled],code')) {
                const caption = (field.labels && field.labels[0]?.innerText) ||
                  field.getAttribute('aria-label') || field.closest('label')?.innerText ||
                  field.parentElement?.parentElement?.innerText || '';
                if (/^(?:organization ID|组织\s*ID|组织编号)(?:\s|$)/i.test(caption.trim())) fields.push(field);
              }
            }
            let ids = 0;
            for (const field of fields) {
              if (!field.getClientRects().length) continue;
              const id = (field.value || field.innerText || '').trim();
              if (!(project ? /^proj[_-][\w-]{8,128}$/ : /^(?:org-?|user-)[\w-]{8,128}$/).test(id)) continue;
              ++ids;
              const digest = await crypto.subtle.digest('SHA-256',new TextEncoder().encode(id));
              const hex = Array.from(new Uint8Array(digest),b=>b.toString(16).padStart(2,'0')).join('');
              if (hex === (proof.project || proof.org)) return 'match';
            }
            if (/you (?:do not|don't) have (?:access|permission)|access denied|没有权限|无权访问/i.test(document.body?.innerText||'')) return 'permission';
            return ids ? 'other' : 'loading';
          },proof);
          if (status === 'permission') return {status};
          if (status === 'match' && isAt(base+section) && await doc.evaluate(d=>d===document).catch(()=>false))
            return {...balance,matched:true};
          if (status === 'other' && sawIds) return {status:'mismatch'};
          sawIds = status === 'other';
        }
        return {status:'unavailable'};
      } finally {
        if (!page.isClosed() && (isAt(base+section) || isAt(target) || isAt(base+'billing') ||
            page.url()==='about:blank' || login())) await page.close();
      }
    }"""

    @classmethod
    def read(cls, config):
        try:
            proof = json.loads(sys.stdin.readline(256))
            if (not isinstance(proof, dict) or set(proof) != {"project", "org"} or not any(proof.values()) or
                    any(v is not None and not re.fullmatch("[0-9a-f]{64}", v) for v in proof.values())):
                return {"status": "invalid"}
            profile = str(Path(os.environ["LOCALAPPDATA"]) / "Google" / "Chrome" / "User Data")
            _, token = DailyTokenTabPort().credential(sys.modules[__name__])
            if not token:
                return {"status": "connect"}
            reader = cls(daily_chrome_connector(config, token), profile, protect_member_reconnect=True)
            try:
                reader.initialize()
                code = (cls.READ.replace("__PROOF__", json.dumps(proof))
                        .replace("__TIMEOUT__", str(cls.PAGE_SECONDS * 1000)).replace("__POLL__", str(cls.POLL_MS)))
                raw = reader.tool("browser_run_code_unsafe", {"code": code}, timeout=cls.PAGE_SECONDS + 6)
                result = json.loads(raw.split("### Result", 1)[1].split("###", 1)[0].strip())
                if result.get("status") in ("login", "connect", "permission", "busy", "mismatch"):
                    return {"status": result["status"]}
                if result.get("status") == "ok" and result.get("matched") is True:
                    return {key: result.get(key) for key in ("status", "matched", "usd", "expires", "expiringUsd")}
            finally:
                reader.close()
        except (BrowserNotRunning, ConfigurationError, MemberReconnectRequired):
            return {"status": "connect"}
        except (TimeoutError, BrowserActionError):
            return {"status": "busy"}
        except Exception:
            pass  # Browser diagnostics may contain account text.
        return {"status": "unavailable"}


def read_gemini_usage(config, profile, executable, scope):
    # Use the same demand-started broker as the work's conversations. No Chrome launch or binding change.
    if scope not in ("daily", "dedicated"):
        return {"status": "connect"}
    try:
        with connect_browser_session(config, profile, executable) as client:
            client.send_bytes(json.dumps({"kind": "account-usage", "scope": scope}).encode())
            if not client.poll(GeminiUsageLane.REPLY_SECONDS):
                return {"status": "busy"}
            reply = json.loads(client.recv_bytes(4096))
            if reply.get("status") in ("connect", "busy"):
                return {"status": reply["status"]}
            return GeminiUsageLane.normalize(reply)
    except Exception:
        return {"status": "unavailable"}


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
    task_tab_router = DailyTaskTabRouter(config, daily_profile)
    daily_credential_path = Path(os.environ["LOCALAPPDATA"]) / "DailyWorkDesk" / "gemini-daily-chrome.dat"
    daily_anchors = {}
    primary_anchors = {}
    offline_since = {}
    daily_due = {}
    actions_path, actions = None, None
    renewed = deque(maxlen=128)
    usage = GeminiUsageLane(config, profile)
    deepseek = DeepSeekBrokerLane(config, str(daily_profile), executable)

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
            try:
                if not client.poll(5):
                    client.close()
                    continue
                message = json.loads(client.recv_bytes(8192))
            except (EOFError, OSError, ValueError):
                client.close()
                continue
            if isinstance(message, dict):
                if message.get("kind") == "account-usage":
                    usage.offer(client, message)
                    continue
                # Read-only version handshake: the running backend reports the hash of the
                # module it actually loaded. No work data, no URL, no authorization needed.
                if message.get("kind") == "version-probe":
                    with client:
                        try:
                            # Report the identity captured when this process loaded the module,
                            # never the current contents of a file that may have been replaced.
                            client.send_bytes(json.dumps({"Kind": "version-probe", "ModuleHash": LOADED_MODULE_HASH}).encode())
                        except (EOFError, OSError):
                            pass
                    continue
                if message.get("provider") == "DeepSeek" and deepseek.offer(client, message):
                    continue
                with client:
                    try:
                        client.send_bytes(json.dumps({"Thread": message.get("target"), "Code": "browser-session-busy"
                                                      if message.get("provider") == "DeepSeek" else "provider-not-supported"}).encode())
                    except (EOFError, OSError):
                        pass
                continue
            with client:
                try:
                    work, target, kind, item = message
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
                    if request.get("preferDaily") and not request.get("requireManagedGeminiControl"):
                        try:
                            task_group = task_tab_router.group_for(request)
                        except ConfigurationError as exc:
                            task_tab_router.disconnect(bot_scope(request) or work)
                            status = str(exc)
                            reply = actions.registered_upload_reply(request, status, status)
                            client.send_bytes(json.dumps({"reply": reply, "status": status}).encode())
                            continue
                        if task_group is None and re.fullmatch(r"[A-Za-z0-9_-]{1,60}", work):
                            task_group = "DailyWorkDesk-" + work
                        if task_group is not None:
                            reply, status = task_tab_router.dispatch(actions, request, task_group, kind,
                                renew=lambda: authorized_request(work, target, kind, item))
                            client.send_bytes(json.dumps({"reply": reply, "status": status}).encode())
                            continue
                        if kind != "history":
                            task_tab_router.disconnect(bot_scope(request) or work)
                    if kind == "history":
                        status = "未找到当前工作的专属标签组，仅显示本地缓存"
                        reply = {"Thread": target, "State": status, "ObservationOnly": True, "Messages": []}
                        client.send_bytes(json.dumps({"reply": reply, "status": status}).encode())
                        continue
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
                    if request.get("preferDaily") and request.get("requireManagedGeminiControl"):
                        status = "当前工作强制专用后台控制；日常 Chrome 不接管或发送"
                        reply = actions.registered_upload_reply(request, status, "binding-control-unverified")
                        client.send_bytes(json.dumps({"reply": reply, "status": status}).encode())
                        continue
                    if request.get("preferDaily"):
                        receipt_only = actions.expired_direct_receipt_only(request)
                        wants_send = actions.fallback_send_request(request) is not None
                        try:
                            can_resume = actions.pending_daily_reopen(request) is not None
                            connection = daily_connection(use_existing_only=receipt_only and not can_resume)
                            if (wants_send and not can_resume and kind != "open-daily" and connection is not None and
                                    connection.opened_bound_conversations is not None and
                                    (target not in connection.opened_bound_conversations or request.get("autoReconnect"))):
                                channel = actions.BoundGeminiCommand(connection)
                                restore = bool(request.get("autoReconnect"))
                                refusal_reopen = actions.fixed_refusal_reopen_marker(request, "daily")
                                if refusal_reopen.exists():
                                    if not hasattr(connection, "fixed_refusal_reopens"):
                                        connection.fixed_refusal_reopens = {}
                                    connection.fixed_refusal_reopens[target] = refusal_reopen
                                # An authorized daily-Chrome send may have no CDP tab inventory.
                                # Use the read-only visible inventory fallback before giving up;
                                # duplicate bound pages are still rejected below.
                                if not channel.select(target, open_missing=True, restore_missing=restore,
                                                      repair_external=False,
                                                      allow_visible_inventory=False, auto_foreground=False):
                                    raise BrowserNotRunning(channel.selection_status())
                                refusal_reopen.unlink(missing_ok=True)
                                connection.opened_bound_conversations.add(target)
                            reply, status = actions.use_daily_primary(connection, actions, request, kind == "open-daily")
                        except (BrowserNotRunning, actions.BrowserNotRunning) as exc:
                            status = str(exc)
                            if not receipt_only and kind != "open-daily" and not actions.background_gemini_request(request):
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
                    if dedicated and not request.get("requireManagedGeminiControl") and work_key in daily_anchors:
                        try:
                            observed, observed_status = actions.read_daily_backup(daily_connection(use_existing_only=True), actions, request,
                                                                                 daily_anchors[work_key])
                        except (RuntimeError, OSError, TimeoutError):
                            observed = None
                        if observed is not None:
                            client.send_bytes(json.dumps({"reply": observed, "status": observed_status}).encode())
                            continue
                    identity = (work, target, kind, item)
                    if dedicated and endpoint is None and request.get("requireManagedGeminiControl"):
                        status = "受管专用 Chrome 不可用，不切换账号或日常通道"
                        reply = actions.registered_upload_reply(request, status, "binding-control-unverified")
                        client.send_bytes(json.dumps({"reply": reply, "status": status}).encode())
                        continue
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
                    if dedicated and not request.get("requireManagedGeminiControl") and identity in daily_due and actions.fallback_send_request(request) is not None:
                        head = subprocess.run([executable, "--gemini-queue", work, target], capture_output=True,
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
                            head = subprocess.run([executable, "--gemini-queue", work, target], capture_output=True,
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
                                     (direct and not actions.direct_has_claim(direct)))):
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


DEEPSEEK_COMPOSER = r"""
const visible = n => n.getClientRects().length && !n.closest('[hidden],[aria-hidden="true"]');
const editors = [...document.querySelectorAll('textarea,[contenteditable="true"][role="textbox"]')]
    .filter(e => visible(e) && !e.disabled && !e.readOnly);
const val = e => (e.value ?? e.innerText ?? '').replace(/\r\n?/g, '\n');
const pending = () => !!document.querySelector('pending-request,[data-streaming="true"],[data-is-streaming="true"]')
    || [...document.querySelectorAll('[aria-label],[title]')].some(e => visible(e) &&
       /^(停止生成|停止回复|Stop generating|Stop responding)$/i.test(e.getAttribute('aria-label') || e.getAttribute('title') || ''));
const send = [...document.querySelectorAll('button,[role="button"]')].filter(b => visible(b) &&
    (/^(发送|发送消息|Send|Send message)$/i.test(b.getAttribute('aria-label') || b.getAttribute('title') || '') ||
     b.matches('[data-testid="send-button"],[data-testid="send-message-button"],[role="button"].ds-button--primary.ds-button--filled.ds-button--circle')));
const previewSelector='[data-testid="attachment-preview"],[data-testid="attachment-chip"],[data-testid="file-preview"],[data-testid="attachment-item"],[data-file-name]';
// Native DeepSeek composer cards. Their unlabeled close controls are separate from the preview button.
const nativeCards='.d5fa3d1b,._25c7358';
const composerHistory='.ds-virtual-list-visible-items,[data-message-id],[data-message-author-role],[data-message-role],.ds-message';
const removeLabel=/^(?:(?:移除|删除|取消)(?:附件|图片|文件)|(?:Remove|Delete) (?:attachment|image|file))(?:$|[:： ])/i;
const isImageFileName=name=>/\.(png|jpe?g|gif|webp|bmp|avif|hei[cf]|tiff?)$/i.test(name);
function draftCards(root){
    const selectors=nativeCards+','+previewSelector;
    return [...(root||document).querySelectorAll(selectors)].filter(n=>visible(n)&&!n.closest(composerHistory)&&
        !n.parentElement?.closest(selectors));
}
function draftFilesPresent(root){
    return draftCards(root).length>0||[...(root||document).querySelectorAll('input[type=file]')].some(n=>n.files?.length)||
        [...(root||document).querySelectorAll('img[alt],button[aria-label],[role="button"][aria-label],button[title]')].some(n=>
            visible(n)&&!n.closest(composerHistory)&&
            (removeLabel.test(n.getAttribute('aria-label')||n.getAttribute('title')||'')||
             n.matches('img[alt]')&&n.closest('button,[role="button"]')&&isImageFileName(n.alt.trim())));
}
const attached=draftFilesPresent(null);
function attachmentScope(editor,button){
    if(!editor||!button)return null;
    let scoped=null;
    for(let root=editor.parentElement;root&&root!==document.body;root=root.parentElement){
        if(root.querySelector(composerHistory)||
           editors.some(n=>n!==editor&&root.contains(n)))break;
        if(root.contains(button)&&root.querySelector('input[type=file],'+nativeCards+','+previewSelector))scoped=root;
    }
    return scoped;
}
function attachmentInputs(root,files){
    if(!root)return [];
    return [...root.querySelectorAll('input[type=file]')].filter(i=>{
        if(i.disabled || i.webkitdirectory || i.files?.length || files.length>1&&!i.multiple) return false;
        const accepts=i.accept.toLowerCase().split(',').map(a=>a.trim()).filter(Boolean);
        return files.every(f=>!accepts.length||accepts.some(a=>a===f.type||a===f.type.split('/')[0]+'/*'||
            (a.startsWith('.')&&f.name.toLowerCase().endsWith(a))));
    });
}
const localImageSrc=img=>img.currentSrc||img.getAttribute('src')||'';
function freshDraftImages(root,own){
    if(!own?.beforeImages||own.scope!==root)return [];
    return [...root.querySelectorAll('img')].filter(n=>visible(n)&&!n.closest(composerHistory)&&
        (!own.beforeImages.has(n)||own.beforeImages.get(n)!==localImageSrc(n))&&
        /^(blob:|data:image\/)/i.test(localImageSrc(n)));
}
function nativeImageDraftNames(root,own,files){
    if(!own?.beforeImages||own.scope!==root||!own.selected)return [];
    const verified=own.selected.filter(f=>isImageFileName(f.name)).map(f=>f.name).sort();
    if(JSON.stringify(verified)!==JSON.stringify(files.map(f=>f.name).sort()))return [];
    const images=[...root.querySelectorAll('img')].filter(img=>visible(img)&&!img.closest(composerHistory)&&
        img.closest('button,[role="button"]')&&
        (!own.beforeImages.has(img)||own.beforeImages.get(img)!==localImageSrc(img))&&
        (isImageFileName((img.getAttribute('alt')||'').trim())||/^(blob:|data:image\/)/i.test(localImageSrc(img))));
    if(images.length!==files.length)return [];
    const names=[];
    for(const img of images){
        const tree=img.closest('button,[role="button"]');
        if(!root.contains(tree)||!visible(tree)||!img.complete||!img.naturalWidth||!localImageSrc(img)||
           tree.getAttribute('aria-busy')==='true')return [];
        const name=(img.getAttribute('alt')||'').trim();
        if(!verified.includes(name))return [];
        names.push(name);
    }
    return names.sort();
}
function verifiedImageDraft(root,own,files){
    if(!own?.images||own.scope!==root||own.images.length!==files.length||
       JSON.stringify(own.selected.map(f=>f.name).sort())!==JSON.stringify(files.map(f=>f.name).sort()))return false;
    const fresh=freshDraftImages(root,own);
    return fresh.length===own.images.length&&own.images.every(({node,src})=>
        fresh.includes(node)&&node.complete&&node.naturalWidth>0&&localImageSrc(node)===src);
}
async function authenticateDraftImages(root,own){
    if(!own?.selected?.length||own.scope!==root||
       !own.selected.every(f=>/^image\//i.test(f.type)))return;
    const fresh=freshDraftImages(root,own);
    if(fresh.length!==own.selected.length||fresh.some(n=>!n.complete||!n.naturalWidth))return;
    if(own.images?.every(({node,src})=>fresh.includes(node)&&localImageSrc(node)===src))return;
    const matches=[];
    const remaining=own.selected.slice();
    for(const node of fresh){
        const src=localImageSrc(node);
        let blob;
        try {
            const resp=await fetch(src);
            if(!resp.ok)return;
            blob=await resp.blob();
        } catch (_) {return;}
        if(!remaining.some(f=>f.size===blob.size&&f.type===blob.type))return;
        const got=new Uint8Array(await blob.arrayBuffer());
        let found=-1;
        for(let i=0;i<remaining.length;i++){
            const f=remaining[i];
            if(f.size!==blob.size||f.type!==blob.type)continue;
            const wanted=new Uint8Array(await f.arrayBuffer());
            if(got.every((b,j)=>b===wanted[j])){found=i;break;}
        }
        if(found<0||localImageSrc(node)!==src)return;
        remaining.splice(found,1);
        matches.push({node,src});
    }
    own.images=matches;
}
function sameAttachmentSelection(own,files){
    if(!own?.selected||own.selected.length!==files.length||!own.scope?.isConnected)return false;
    if(JSON.stringify(own.selected.map(f=>f.name).sort())!==JSON.stringify(files.map(f=>f.name).sort()))return false;
    const active=own.input?.files;
    if(active?.length)return active.length===own.selected.length&&
        [...active].every((f,i)=>f===own.selected[i]);
    // Some image pickers clear the native input after React accepts it.
    return attachmentState(own.scope,files)==='DWD_UPLOAD_READY';
}
function attachmentState(root,files){
    if(!root)return 'DWD_UPLOAD_UNCONFIRMED';
    const previews=[...root.querySelectorAll(previewSelector)].filter(n=>visible(n) &&
      !n.parentElement?.closest(previewSelector) && !n.closest('.ds-virtual-list-visible-items,[data-message-id],[data-message-author-role],[data-message-role],.ds-message'));
    const status=[...root.querySelectorAll('[data-upload-state],[data-upload-status],[role=alert],[role=progressbar],[aria-busy=true]')].filter(n=>visible(n)&&
      !n.closest('.ds-virtual-list-visible-items,[data-message-id],[data-message-author-role],[data-message-role],.ds-message'));
    const cards=draftCards(root).filter(n=>n.matches(nativeCards));
    if(cards.some(n=>n.matches('.b909beb4,._6e3a316')||n.querySelector('.f90eff51')))return 'DWD_UPLOAD_FAILED';
    if(cards.some(n=>n.matches('._660dfb3')||n.querySelector('.fb3b3771._8c4103e,._53e06d4')))return 'DWD_UPLOAD_BUSY';
    const attr=n=>[n.getAttribute('data-upload-state'),n.getAttribute('data-upload-status')].join(' ');
    if([...previews,...status].some(n=>/\b(failed|failure|error)\b/i.test(attr(n))||
        /上传失败|未能上传|upload failed|failed to upload/i.test(n.textContent||'')))return 'DWD_UPLOAD_FAILED';
    if([...previews,...status].some(n=>/\b(uploading|pending|processing|scanning)\b/i.test(attr(n))||
        n.matches('[role=progressbar],[aria-busy=true]')))return 'DWD_UPLOAD_BUSY';
    const names=previews.filter(n=>!n.closest(nativeCards)).map(n=>(n.getAttribute('data-file-name')||
      n.querySelector('[data-file-name]')?.getAttribute('data-file-name')||
      n.querySelector('[data-testid="attachment-name"],[data-testid="file-name"]')?.textContent||'').trim()).sort();
    const expected=files.map(f=>f.name).sort();
    const owned=window.__dailyWorkDeskDeepSeekDraft;
    const images=expected.filter(isImageFileName);
    if(cards.length){
        const nativeNames=nativeImageDraftNames(root,owned,files.filter(f=>isImageFileName(f.name)));
        const documents=cards.filter(n=>n.matches('._25c7358')).map(n=>(n.querySelector('.e70accd6')?.textContent||'').trim());
        const provenImages=nativeNames.length===images.length?nativeNames:
            images.length===expected.length&&verifiedImageDraft(root,owned,files)?images:[];
        return cards.length===provenImages.length+documents.length&&
            JSON.stringify([...names,...provenImages,...documents].sort())===JSON.stringify(expected)
                ? 'DWD_UPLOAD_READY':'DWD_UPLOAD_UNCONFIRMED';
    }
    if(JSON.stringify(names)===JSON.stringify(expected))return 'DWD_UPLOAD_READY';
    if(names.length>expected.length||names.some(n=>n&&!expected.includes(n)))return 'DWD_UPLOAD_UNCONFIRMED';
    const ready=verifiedImageDraft(root,owned,files)||
        JSON.stringify(nativeImageDraftNames(root,owned,files))===JSON.stringify(expected);
    return ready?'DWD_UPLOAD_READY':'DWD_UPLOAD_UNCONFIRMED';
}
const sendReady=b=>b&&b.isConnected&&!b.disabled&&!b.classList.contains('ds-button--disabled')&&
    b.getAttribute('aria-disabled')!=='true';
function writeDraftText(field,text){
    if(field instanceof HTMLTextAreaElement)
        Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype,'value').set.call(field,text);
    else field.innerText=text;
    field.dispatchEvent(new InputEvent('input',{bubbles:true,composed:true,
        inputType:text?'insertText':'deleteContentBackward',data:text||null}));
}
function removeDraftControl(card){
    const matches=[...card.querySelectorAll('button,[role="button"],.c8b3f8a6,._8402d8c')].filter(n=>visible(n)&&
        !n.disabled&&n.getAttribute('aria-disabled')!=='true'&&
        ((card.matches('.d5fa3d1b')&&n.matches('.c8b3f8a6'))||
         (card.matches('._25c7358')&&n.matches('._8402d8c'))||
         removeLabel.test(n.getAttribute('aria-label')||n.getAttribute('title')||'')));
    return matches.length===1?matches[0]:null;
}
"""


def deepseek_json_result(raw):
    value = raw.split("### Result", 1)[1].split("###", 1)[0].strip()
    return json.loads(value)


DEEPSEEK_PROVEN_NO_CLICK = frozenset({
    "DWD_NOT_CLICKED", "DWD_COMPOSER_UNAVAILABLE", "DWD_SEND_UNAVAILABLE",
    "DWD_UPLOAD_UNCONFIRMED", "DWD_UPLOAD_FAILED", "DWD_UPLOAD_DEADLINE",
})


def deepseek_prepare_budget(deadline, has_files):
    seconds = min(38 if has_files else 12, deadline - time.time() - 10)
    return seconds if seconds > 2 else 0


def deepseek_click_outcome(raw):
    # Same click vocabulary as Gemini; no transport response is not a confirmed click.
    if not isinstance(raw, str):
        return "DWD_CLICK_UNKNOWN"
    result = raw.split("### Ran", 1)[0]
    for outcome in ("DWD_CLICKED", "DWD_NOT_CLICKED", "DWD_EARLIER_CLICK", "DWD_SEND_UNAVAILABLE",
                    "DWD_BOUNDARY_CHANGED", "DWD_DRAFT_CHANGED", "DWD_COMPOSER_UNAVAILABLE",
                    "DWD_UPLOAD_UNAVAILABLE", "DWD_UPLOAD_UNCONFIRMED", "DWD_UPLOAD_FAILED", "DWD_UPLOAD_DEADLINE",
                    "DWD_DRAFT_CLEAR_UNAVAILABLE"):
        if ('"' + outcome + '"') in result:
            return outcome
    return "DWD_CLICK_UNKNOWN"


def web_prompt_matches(row, expected, names):
    def body(value):
        return (value or "").replace("\r\n", "\n").replace("\r", "\n").strip()
    actual = row.get("AttachmentNames") or []
    return (sorted(actual) == sorted(names) and
            body(row.get("ReceiptBody") if row.get("ReceiptBody") is not None else row.get("Text")) == body(expected))


def deepseek_direct_tail_rows(observed):
    """Send/receipt evidence only. The passive history cursor does not consume it."""
    if observed.get("active") or observed.get("excludedPartial"):
        return None
    if observed.get("deepseekRowsIssue") == "invalid-row-key":
        rows = (observed.get("deepseekStableHistory") or {}).get("receiptRows")
    elif not observed.get("deepseekRowsIssue") and observed.get("deepseekPageRows"):
        rows = observed.get("output")
    else:
        return None
    if not isinstance(rows, list) or len(rows) < 2 or not all(isinstance(r, dict) for r in rows):
        return None
    ids = [r.get("Id") for r in rows]
    if any(not isinstance(k, str) or not re.fullmatch(r"DeepSeekPageRow:-?[1-9][0-9]{0,11}", k)
           for k in ids) or len(set(ids)) != len(rows):
        return None
    return rows


def deepseek_direct_pair(question, answer, *, legacy=False):
    qid, aid = question["Id"], answer["Id"]
    number = int(aid.split(":")[1])
    if (question.get("Author") != "用户" or answer.get("Author") != "DeepSeek" or number <= 0
            or answer.get("Optimistic") or answer.get("NativeParentId") not in (None, "", qid, "用户:" + qid)):
        return None
    legacy_receipt = question.get("LegacyReceipt") if legacy else None
    if legacy and not legacy_receipt:
        return None
    q = legacy_receipt["Text"] if legacy_receipt else question.get("ReceiptBody") or question.get("Text")
    a = answer.get("Markdown") or answer.get("Text")
    if not isinstance(q, str) or not q.strip() or not isinstance(a, str) or not a.strip():
        return None
    # Provider's rendered adjacent question+answer; identity uses the positive reply, not the temporary question key.
    names = (legacy_receipt or question).get("AttachmentNames") or []
    fingerprint = sha256(json.dumps([q, names, a.strip()],
                                    ensure_ascii=False).encode("utf-8")).hexdigest()
    return number, fingerprint, a.strip()


def deepseek_direct_tail_baseline(observed):
    rows = deepseek_direct_tail_rows(observed)
    if not rows:
        return None
    tail = deepseek_direct_pair(rows[-2], rows[-1])
    if not tail:
        return None
    high = max(int(r["Id"].split(":")[1]) for r in rows)
    return ["DeepSeekTail:%d:%d:%s" % (tail[0], high, tail[1])]


def deepseek_direct_tail_reply(observed, baseline, expected, names):
    rows = deepseek_direct_tail_rows(observed)
    token = re.fullmatch(r"DeepSeekTail:([1-9][0-9]{0,11}):([1-9][0-9]{0,11}):([a-f0-9]{64})", baseline[0])
    if not rows or len(rows) < 4 or token is None:
        return None
    prev = deepseek_direct_pair(rows[-4], rows[-3])
    pair = deepseek_direct_pair(rows[-2], rows[-1])
    legacy = deepseek_direct_pair(rows[-4], rows[-3], legacy=True) if prev else None
    if (not prev or not pair or prev[0] != int(token[1]) or token[3] not in (prev[1], legacy[1] if legacy else None)
            or pair[0] <= int(token[2]) or not web_prompt_matches(rows[-2], expected, names)):
        return None
    # Do not take a new answer for an old question whose positive ID is already in the baseline range.
    qnum = int(rows[-2]["Id"].split(":")[1])
    if 0 < qnum <= int(token[2]):
        return None
    return {"Question": "DeepSeekTurnPrompt:" + str(pair[0]), "AnswerId": rows[-1]["Id"], "Answer": pair[2]}


def deepseek_verify_direct_pair(table, attempt, pair, now):
    # The same answer may be seen once with a temporary question key and once with a final key.
    signature = ("deepseek-direct-pair", pair["AnswerId"], sha256(pair["Answer"].strip().encode("utf-8")).hexdigest())
    before = table.get(attempt)
    if before is None or before[0] != signature:
        table[attempt] = (signature, now)
        return False
    return now - before[1] >= 4


def deepseek_clicked_history_pair(observed, expected, names=(), baseline=None, native=None):
    """Find one completed, fresh native pair; never infer from the answer text."""
    if (not isinstance(observed, dict) or not isinstance(baseline, list) or not baseline
            or len(set(baseline)) != len(baseline) or observed.get("active")
            or observed.get("excludedPartial")):
        return None
    def identity(value):
        if not isinstance(value, str):
            return None
        match = re.fullmatch(r"DeepSeekPageRow:(-?[1-9][0-9]{0,11})", value)
        return int(match.group(1)) if match else None

    anchors = [identity(key) for key in baseline]
    if any(key is None or key <= 0 for key in anchors) or anchors != sorted(anchors):
        return None
    edge = anchors[-1]
    pairs = []
    stable = observed.get("deepseekStableHistory")
    if isinstance(stable, dict):
        stable_pairs = [p for p in (stable.get("pairs") or []) if isinstance(p, list) and len(p) == 2]
        pairs.extend(stable_pairs)
        tail = stable.get("candidate")
        # A temporary key is a counter, not a timestamp; anchor to the completed reply.
        if (observed.get("deepseekRowsIssue") == "invalid-row-key" and not native
                and isinstance(tail, list) and len(tail) == 2 and all(isinstance(r, dict) for r in tail)):
            q, a = tail
            qid, aid = q.get("Id"), a.get("Id")
            qnum, anum = identity(qid), identity(aid)
            earlier = [r for p in stable_pairs for r in p if isinstance(r, dict)]
            prior_ids = [identity(r.get("Id")) for r in earlier]
            body = a.get("Markdown") or a.get("Text")
            if (qnum is not None and qnum < 0 and q.get("Optimistic") is True and q.get("Author") == "用户"
                    and a.get("Author") == "DeepSeek" and a.get("Optimistic") is False
                    and anum is not None and anum > edge and aid == stable.get("tailId")
                    and a.get("NativeParentId") in (None, "", qid, "用户:" + qid)
                    and any(r.get("Id") == baseline[-1] and r.get("Author") == "用户" for r in earlier)
                    and all(n is not None and 0 < n < anum for n in prior_ids)
                    and not any((identity(r.get("Id")) or 0) > edge and r.get("Author") == "用户"
                                and web_prompt_matches(r, expected, names) for r in earlier)
                    and isinstance(body, str) and body.strip() and web_prompt_matches(q, expected, names)):
                return {"Question": "DeepSeekTurnPrompt:" + str(anum), "AnswerId": aid, "Answer": body.strip()}
    if observed.get("deepseekRowsIssue"):
        return None
    rows = observed.get("output") or []
    pairs.extend((q, a) for q, a in zip(rows, rows[1:])
                 if isinstance(q, dict) and isinstance(a, dict)
                 and q.get("Author") == "用户" and a.get("Author") == "DeepSeek")
    matches = set()
    for q, a in pairs:
        if (not isinstance(q, dict) or not isinstance(a, dict) or q.get("Author") != "用户"
                or a.get("Author") != "DeepSeek" or a.get("Optimistic") is True):
            continue
        qid, aid = q.get("Id"), a.get("Id")
        qnum, anum = identity(qid), identity(aid)
        if qnum is None or anum is None or abs(qnum) <= edge or anum <= abs(qnum):
            continue
        if a.get("NativeParentId") not in (None, "", qid, "用户:" + qid):
            continue
        normalized = "DeepSeekTurnPrompt:" + str(abs(qnum)) if qnum < 0 else qid
        if native and native not in (qid, normalized, "DeepSeekTurnPrompt:" + str(abs(qnum))):
            continue
        answer = a.get("Markdown") or a.get("Text")
        if isinstance(answer, str) and answer.strip() and web_prompt_matches(q, expected, names):
            matches.add((normalized, aid, answer.strip()))
    if len(matches) != 1:
        return None
    qid, aid, answer = next(iter(matches))
    return {"Question": qid, "AnswerId": aid, "Answer": answer}


def deepseek_receipt_recheck_allowed(attempt, table, now=None, window=180.0, interval=5.0, limit=18):
    """Bounded read-only rechecks: at most `limit` probes across `window` seconds."""
    now = time.monotonic() if now is None else now
    started, last, count = table.get(attempt, (now, None, 0))
    if now - started >= window or count >= limit:
        # Keep a terminal marker: dropping it would restart a fresh window on the
        # next poll and defeat the bound.
        table[attempt] = (started, last, limit + 1)
        return False
    if last is not None and now - last < interval:
        return False
    table[attempt] = (started, now, count + 1)
    return True


def _ds_drain_tail_diag(channel, key, lines):
    # DIAG-MARK deepseek-tail: one de-identified line per history round.
    # Carries only binding/stage flags and virtual row ids; never message content or URL.
    work = getattr(channel, "_ds_diag_work", "?")
    try:
        stamp = time.strftime("%Y-%m-%dT%H:%M:%S", time.localtime())
        safe = [re.sub(r"[0-9a-f]{16,}", "<hash>", x) for x in lines]
        entry = "%s %s DIAG-MARK tail %s\n" % (stamp, work, " | ".join(safe))
        # Prefer the data directory (parent of shared-conversations); env fallback kept for portability.
        base = Path(__file__).resolve().parent.parent
        env_dir = os.environ.get("DWD_DATA_DIRECTORY")
        if not base.is_dir() and env_dir:
            base = Path(env_dir)
        try:
            base.mkdir(parents=True, exist_ok=True)
            with (base / "deepseek-tail-diag.log").open("a", encoding="utf-8") as stream:
                stream.write(entry)
        except Exception:
            with (Path(os.environ.get("TEMP", ".")) / "deepseek-tail-diag.log").open("a", encoding="utf-8") as stream:
                stream.write(entry)
    except Exception:
        pass
    del lines[:]


def deepseek_virtual_delivery(rows, baseline, expected, names=()):
    # Existing click receipt + exact new text after the last rendered user identity.
    def seq(value):
        key = re.fullmatch(r"DeepSeekPageRow:([1-9][0-9]{0,11})", value or "")
        return int(key.group(1)) if key else 0
    if not baseline or any(not seq(k) for k in baseline):
        return None
    edge = max(map(seq, baseline))
    matched = [r["Id"] for r in rows if r["Author"] == "用户" and seq(r["Id"]) > edge
               and web_prompt_matches(r, expected, names)]
    return matched[0] if len(matched) == 1 else None


def deepseek_virtual_reply(rows, question, baseline, clicked, active):
    # The workbench already verified the exact question and its bound conversation.
    # Row keys are identities, not dense positions; the adapter supplies DOM order.
    if not clicked or active or baseline is None:
        return None
    key = re.fullmatch(r"DeepSeekPageRow:([1-9][0-9]{0,11})", question or "")
    if not key or question in baseline or sum(r["Id"] == question for r in rows) != 1:
        return None
    at = next((i for i, r in enumerate(rows) if r["Id"] == question and r["Author"] == "用户"), -1)
    if at < 0 or at + 1 >= len(rows):
        return None
    reply = rows[at + 1]
    answer_key = re.fullmatch(r"DeepSeekPageRow:([1-9][0-9]{0,11})", reply["Id"] or "")
    if reply["Author"] != "DeepSeek" or not answer_key or int(answer_key.group(1)) <= int(key.group(1)):
        return None
    if sum(row["Id"] == reply["Id"] for row in rows) != 1 or not reply.get("Text"):
        return None
    return reply


def deepseek_passive_pair_candidates(observed):
    # Separate observation from direct-send receipts. Never use a temporary key as identity.
    rows = deepseek_direct_tail_rows(observed)
    if not rows or observed.get("deepseekRowsIssue") != "invalid-row-key":
        return {}
    pairs = {}
    for q, a in zip(rows, rows[1:]):
        pair = deepseek_direct_pair(q, a)
        if not pair:
            continue
        qnumber = int(q["Id"].split(":")[1])
        if qnumber > 0 and qnumber >= pair[0]:
            continue
        pairs[a["Id"]] = (pair[1], q, a)
    return pairs


def deepseek_confirm_passive_candidates(observed, previous, now):
    # The positive completed answer ID is scoped to this binding; two genuine turns
    # remain distinct even if their visible text happens to be identical.
    candidates = deepseek_passive_pair_candidates(observed)
    fresh = {aid: (stamp, now) for aid, (stamp, _, _) in candidates.items()}
    confirmed = {aid for aid, (stamp, _) in fresh.items()
                 if aid in previous and previous[aid][0] == stamp
                 and 0 <= now - previous[aid][1] <= 300}
    return fresh, confirmed


def deepseek_passive_history(observed, target, confirmed_pairs=None):
    # Refuse unreadable or ambiguous histories. This is observation only; native
    # Workbench dispatch receipts use their own matching path, never these rows.
    failed = {"Thread": target, "Code": "deepseek-history-unrecognized"}
    if observed.get("url", "").rstrip("/") != target:
        return failed
    partial = observed.get("deepseekStableHistory")
    high_water = partial.get("highWater") if isinstance(partial, dict) else observed.get("deepseekHistoryHighWater")
    baseline_safe = (not observed.get("active") and not observed.get("excludedPartial")
                     and (not partial or bool(partial.get("tailId"))))
    if observed.get("deepseekRowsIssue"):
        if observed["deepseekRowsIssue"] != "invalid-row-key" or not isinstance(partial, dict):
            return dict(failed, Code="history-" + observed["deepseekRowsIssue"])
        pairs = partial.get("pairs") or []
        ids = set()
        safe = []
        for pair in pairs:
            if not isinstance(pair,list) or len(pair)!=2 or [x.get("Author") for x in pair] != ["用户","DeepSeek"]:
                return failed
            pair_ids = [x.get("Id","") for x in pair]
            if any(not re.fullmatch(r"DeepSeekPageRow:[1-9][0-9]{0,11}", x) or x in ids for x in pair_ids):
                return failed
            if int(pair_ids[0].split(":")[1]) >= int(pair_ids[1].split(":")[1]):
                return failed
            ids.update(pair_ids)
            if (observed.get("active") or observed.get("excludedPartial")) and pair_ids[1] == partial.get("tailId"):
                continue
            safe.extend(pair)
        for aid, (_, prompt, answer) in deepseek_passive_pair_candidates(observed).items():
            if aid not in (confirmed_pairs or ()) or aid in ids:
                continue
            if prompt.get("Optimistic") is True:
                # Alias the temporary question to its positive answer; existing ingest
                # reconciles the alias if a formal question ID appears later.
                qid = "DeepSeekTurnPrompt:" + aid.split(":")[1]
                prompt = dict(prompt, Id=qid)
                if answer.get("NativeParentId"):
                    answer = dict(answer, NativeParentId=qid)
            else:
                qid = prompt["Id"]
            if qid in ids:
                continue
            ids.update((qid, aid))
            safe.extend((prompt, answer))
        if not safe:
            return dict(failed, Code="history-awaiting-stable-id")
        observed = dict(observed, output=safe, recognized=True, deepseekPageRows=True,
                        deepseekRowsIssue=None, excludedPartial=True)
    if not observed.get("recognized"):
        return failed
    rows = observed.get("output", [])
    ids = [row.get("Id") for row in rows]
    if not rows or not all(ids) or len(set(ids)) != len(ids):
        return dict(failed, Code="deepseek-row-identity-unverified")
    # Known virtual-row identities are accepted in visible document order;
    # an explicit native parent is preferable when the website exposes it.
    data = normalize_snapshot(dict(observed, url=target), "DeepSeek", target)
    question = ""
    questions = set()
    for item in data["Messages"]:
        if item["Author"] == "用户":
            question = item["Id"]
            questions.add(question)
        elif item["Author"] == "DeepSeek":
            parent = "用户:" + item["NativeParentId"] if item.get("NativeParentId") else ""
            item["QuestionId"] = parent if parent in questions else question if observed.get("deepseekPageRows") and not parent else ""
            question = ""
    # Keep the frontier independent of the stable-pair subset. An old optimistic
    # question can later settle below an observed committed reply.
    cursor_kind = "virtual" if observed.get("deepseekPageRows") else "native"
    if cursor_kind == "native":
        if not all(re.fullmatch(r"[1-9][0-9]{0,11}", x) for x in ids):
            return dict(failed, Code="history-cursor-unverified")
        numbers = list(map(int, ids))
        if numbers != sorted(numbers):
            return dict(failed, Code="history-cursor-unverified")
        high_water = numbers[-1]
    if not isinstance(high_water, int) or not 0 < high_water <= 999999999999:
        return dict(failed, Code="history-cursor-unverified")
    return {"Thread": target, "Code": "history-observed", "History": data,
            "HistoryCursor": high_water, "HistoryCursorKind": cursor_kind,
            "HistoryBaselineSafe": baseline_safe,
            "Detail": "history-deferred-row-key" if partial else None}


class DeepSeekDailyDelivery:
    def __init__(self, config, profile):
        self.profile = profile
        self.tabs = DailyTaskTabRouter(config, profile)
        self.reply_stability = {}
        self.invalid_history_seen = {}
        self.receipt_refreshes = set()
        self.passive_tail_seen = {}
        self.click_rechecks = {}

    def close(self):
        for group in list(self.tabs.connections):
            self.tabs.disconnect(group)

    def connection(self, group, target, prepare=False, explicit=False, recovery=None):
        if not is_default_chrome(self.profile) or not re.fullmatch(r"DailyWorkDesk-DeepSeek-[a-zA-Z0-9_-]{1,60}", group):
            raise BrowserNotRunning("invalid-bound-scope")
        request = {"workId": group, "target": target}
        if recovery is not None:
            request.update(recovery)
        return self.tabs.resolve(sys.modules[__name__], request, group, explicit=explicit, start=prepare,
                                 recover=recovery is not None, provider="DeepSeek")

    @staticmethod
    def observe(reader, target):
        guard = "if(location.href!==" + json.dumps(target) + "&&location.href!==" + json.dumps(target + "/") + ")return null;"
        return decode_extraction(reader.tool("browser_evaluate", {"function": "()=>{" + guard + "return (" + EXTRACT + ")();}"}))

    def refresh_receipt_view(self, reader, target, group, req, observed):
        # Only repair a known on-page send, after the rendered conversation can settle.
        attempt = req.get("attempt")
        if not attempt or not req.get("clickConfirmed") or req.get("send") or observed.get("active"):
            self.invalid_history_seen.pop(group, None)
            return False
        epoch = observed.get("pageEpoch")
        previous, since = self.invalid_history_seen.get(group, (None, 0))
        now = time.monotonic()
        if epoch != previous:
            self.invalid_history_seen[group] = (epoch, now)
            return False
        if now - since < 8 or attempt in self.receipt_refreshes:
            return False
        js = r"""async p=>{
            const match=()=>p.context().pages().length===1 && [PARTS].includes(p.url());
            if(!match())return false;
            const idle=await p.evaluate(()=>{
                COMPOSER
                return editors.length===1&&!val(editors[0])&&!pending()&&!attached&&send.length===1;
            });
            if(!idle||!match())return false;
            await p.reload({waitUntil:"commit",timeout:8000});
            return match();
        }"""
        js = js.replace("PARTS", json.dumps(target) + "," + json.dumps(target + "/"), 1).replace("COMPOSER", DEEPSEEK_COMPOSER, 1)
        # Do not plan a second navigation when the first returned an unknown result.
        self.receipt_refreshes.add(attempt)
        launched = deepseek_json_result(reader.tool("browser_run_code_unsafe", {"code": js})) is True
        if not launched:
            self.receipt_refreshes.discard(attempt)
        return launched

    def run(self, target, req):
        check_target("DeepSeek", target)
        group, expected = req["group"], req["body"]
        result = {"Thread": target, "Code": "history-not-ready"}
        reader = None
        try:
            # Only a new, authorized request can prepare a blank slot. Receipt checks and probes cannot.
            prepare = bool(req.get("attempt")) and not req.get("send") and req.get("baseline") is None
            explicit = bool(req.get("openNonce"))
            recovery = ({"executable": req["executable"], "providerWorkId": req["workId"],
                         "recoveryTicket": req["attempt"]}
                        if prepare and req.get("canRecover") is True else None)
            if req.get("history"):
                # Reuse the already attached dedicated connection; a listener
                # cannot request a second extension session or create a blank group.
                binding = "scope-connected"
                key = (group, target)
                previous_tail = self.passive_tail_seen.get(key, {})
                self._ds_diag_work = req.get("workId", "?")
                # DIAG-MARK deepseek-tail: record why a candidate can/cannot confirm. No text, no URL.
                _dsdiag = getattr(self, "_ds_tail_diag", None)
                if _dsdiag is None:
                    _dsdiag = self._ds_tail_diag = []
                _dsdiag.append("enter binding=%s prev=%s" % (binding, "yes" if previous_tail else "no"))
                try:
                    reader = self.connection(group, target)
                    observed = self.observe(reader, target)
                except BrowserNotRunning as exc:
                    binding = "observed-existing-page"
                    code = str(exc).split(" · ", 1)[0]
                    _dsdiag.append("browser-fallback code=%s" % code)
                    if code in ("task-tab-token-connecting", "task-tab-token-retry-wait", "task-tab-token-connection-unconfirmed"):
                        _dsdiag.append("early-return-observation-paused")
                        _ds_drain_tail_diag(self, key, _dsdiag)
                        return dict(result, Code=code)
                    try:
                        count, raw = ExistingConversationTab(self.profile).read(target, EXTRACT, exact=True, allow_slash=True)
                        if count != 1:
                            self.passive_tail_seen.pop(key, None)
                            _dsdiag.append("early-return bound-tab-mismatch reset")
                            _ds_drain_tail_diag(self, key, _dsdiag)
                            return dict(result, Code="bound-tab-mismatch")
                        observed = decode_extraction(raw)
                    except (TabNotObservable, ValueError, TypeError):
                        _dsdiag.append("early-return extraction-failed")
                        _ds_drain_tail_diag(self, key, _dsdiag)
                        return dict(result, Code=code)
                if not observed:
                    _dsdiag.append("early-return no-observation")
                    _ds_drain_tail_diag(self, key, _dsdiag)
                    return dict(result, Code="deepseek-history-unrecognized")
                if observed.get("url", "").rstrip("/") != target:
                    self.passive_tail_seen.pop(key, None)
                    return dict(result, Code="history-binding-mismatch")
                fresh, confirmed = deepseek_confirm_passive_candidates(observed, previous_tail, time.monotonic())
                if fresh:
                    if key not in self.passive_tail_seen and len(self.passive_tail_seen) >= 512:
                        self.passive_tail_seen.clear()
                    self.passive_tail_seen[key] = fresh
                else:
                    self.passive_tail_seen.pop(key, None)
                _dsdiag.append("pairs=%s confirmed=%s" % (len(fresh), len(confirmed)))
                _ds_drain_tail_diag(self, key, _dsdiag)
                return dict(deepseek_passive_history(observed, target, confirmed), HistoryBinding=binding)
            if recovery is None:
                reader = self.connection(group, target, prepare=prepare, explicit=explicit)
            else:
                reader = self.connection(group, target, prepare=prepare, explicit=explicit, recovery=recovery)
            # Like Gemini, successful takeover reports only the unique, authorized URL.
            # Reading history or confirming send readiness is a separate operation.
            if explicit:
                return dict(result, Code="scope-connected")
            observed = self.observe(reader, target)
            if not observed or observed.get("url", "").rstrip("/") != target:
                return dict(result, Code="deepseek-history-unrecognized")
            saved_baseline = req.get("baseline")
            tail_mode = (isinstance(saved_baseline, list) and len(saved_baseline) == 1
                         and isinstance(saved_baseline[0], str) and saved_baseline[0].startswith("DeepSeekTail:"))
            tail_ids = deepseek_direct_tail_baseline(observed) if tail_mode or (
                prepare and (observed.get("deepseekPageRows") or observed.get("deepseekRowsIssue") == "invalid-row-key")) else None
            if tail_mode and not req.get("send"):
                if req.get("clickConfirmed") is not True and req.get("receiptLookup") is not True:
                    return dict(result, Code="receipt-unconfirmed", Detail="click-unconfirmed")
                attempt = req["attempt"]
                if not deepseek_receipt_recheck_allowed(attempt, self.click_rechecks):
                    return dict(result, Code="receipt-recheck-pending")
                pair = deepseek_direct_tail_reply(observed, saved_baseline, expected,
                                                  [f["Name"] for f in req.get("attachments") or []])
                if not pair:
                    return dict(result, Code="receipt-unconfirmed", Detail="anchored-complete-turn-not-observed")
                if deepseek_verify_direct_pair(self.reply_stability, attempt, pair, time.monotonic()):
                    return dict(result, Code="reply-verified", **pair)
                return dict(result, Code="reply-verified-pending", Question=pair["Question"],
                            Detail="waiting-for-stable-answer")
            if tail_mode and tail_ids != saved_baseline:
                return dict(result, Code="DWD_DRAFT_CHANGED", Detail="deepseek-tail-baseline-changed")
            if observed.get("deepseekRowsIssue") and not tail_ids:
                if (observed["deepseekRowsIssue"] == "invalid-row-key" and not prepare and not req.get("send")
                        and req.get("clickConfirmed") is True and req.get("baseline") and not req.get("native")):
                    attempt = req["attempt"]
                    if not deepseek_receipt_recheck_allowed(attempt, self.click_rechecks):
                        return dict(result, Code="receipt-recheck-pending")
                    pair = deepseek_clicked_history_pair(observed, expected,
                        [f["Name"] for f in req.get("attachments") or []], req["baseline"])
                    if pair:
                        if deepseek_verify_direct_pair(self.reply_stability, attempt, pair, time.monotonic()):
                            return dict(result, Code="reply-verified", **pair)
                        return dict(result, Code="reply-verified-pending", Question=pair["Question"],
                                    Detail="waiting-for-stable-answer")
                    return dict(result, Code="receipt-unconfirmed", Detail="unique-complete-turn-not-observed")
                return dict(result, Code="history-" + observed["deepseekRowsIssue"])
            self.invalid_history_seen.pop(group, None)
            if not observed.get("recognized") and not tail_ids:
                return dict(result, Code="deepseek-history-unrecognized")
            rows = observed.get("output") or []
            user_ids = tail_ids or [row.get("Id") for row in rows if row.get("Author") == "用户"]
            if not user_ids or any(not isinstance(i, str) or not i or "\n" in i or "\r" in i for i in user_ids) or len(set(user_ids)) != len(user_ids):
                return dict(result, Code="deepseek-row-identity-unverified")
            baseline = req.get("baseline")
            attachments = req.get("attachments") or []
            names = [file["Name"] for file in attachments]
            if req.get("send"):
                if baseline != user_ids or observed.get("active") or observed.get("excludedPartial"):
                    return dict(result, Code="DWD_DRAFT_CHANGED")
                # Both locator scope and destination are rechecked inside one browser operation.
                files = []
                if attachments:
                    # Local input is the same exact-bound authorized manifest Gemini uses, not paths from the page.
                    if sum(file["Bytes"] for file in attachments) > 50 * 1024 * 1024:
                        return dict(result, Code="DWD_UPLOAD_UNAVAILABLE", Detail="native-file-payload-limit")
                    for file in attachments:
                        path = Path(file["Path"])
                        if path.is_symlink() or not path.is_file() or path.stat().st_size != file["Bytes"]:
                            return dict(result, Code="DWD_UPLOAD_UNAVAILABLE", Detail="attachment-file-not-verified")
                        data = path.read_bytes()
                        if len(data) != file["Bytes"]:
                            return dict(result, Code="DWD_UPLOAD_UNAVAILABLE", Detail="attachment-file-not-verified")
                        files.append({"name": file["Name"], "type": mimetypes.guess_type(file["Name"])[0] or "application/octet-stream",
                                      "size": len(data), "bytes": base64.b64encode(data).decode("ascii")})
                payload = json.dumps({"target": target, "text": expected.replace("\r\n", "\n").replace("\r", "\n"),
                                      "attempt": req["attempt"], "files": files, "deadline": req["deadline"] * 1000,
                                      "settle": BoundGeminiCommand.attachment_settle_seconds(req) * 1000}, ensure_ascii=True)
                operation = r"""async p=>{
                   const v=PAYLOAD;
                   const bound=()=>p.context().pages().length===1 && [v.target,v.target+'/'].includes(p.url());
                   if(!bound())return 'DWD_BOUNDARY_CHANGED';
                   if(Date.now()>=v.deadline)return 'DWD_UPLOAD_DEADLINE';
                   const editor = await p.evaluateHandle(v=>{
                       if(![v.target,v.target+'/'].includes(location.href))return null;
                       COMPOSER
                       if(editors.length!==1||pending()||send.length!==1)return null;
                       return editors[0];
                   },v);
                   let replacedDraft=false;
                   try {
                       const field=editor.asElement();
                       if(!field)return 'DWD_COMPOSER_UNAVAILABLE';
                       if(!bound())return 'DWD_BOUNDARY_CHANGED';
                       const cleared=await p.evaluate(async ({field,target,deadline})=>{
                           COMPOSER
                           const found=attachmentScope(field,send[0]);
                           const stillBound=()=>Date.now()<deadline&&[target,target+'/'].includes(location.href)&&field.isConnected&&
                               !pending()&&(!found||found.isConnected&&found.contains(field));
                           if(editors.length!==1||editors[0]!==field||send.length!==1||!stillBound())return 'DWD_DRAFT_CHANGED';
                           if(attached&&!found)return 'DWD_DRAFT_CLEAR_UNAVAILABLE';
                           const oldText=val(field), oldCards=found?draftCards(found):[];
                           const inputFiles=()=>found?[...found.querySelectorAll('input[type=file]')].filter(n=>n.files?.length):[];
                           const oldFiles=new Map(inputFiles().map(input=>[input,[...input.files]]));
                           const sameFiles=()=>inputFiles().every(input=>{
                               const before=oldFiles.get(input);
                               return before?.length===input.files.length&&[...input.files].every((file,i)=>file===before[i]);
                           });
                           if(oldCards.some(card=>!removeDraftControl(card)))return 'DWD_DRAFT_CLEAR_UNAVAILABLE';
                           if(attached&&!oldCards.length&&!oldFiles.size)
                               return 'DWD_DRAFT_CLEAR_UNAVAILABLE';
                           const until=Math.min(deadline,Date.now()+5000);
                           for(const card of oldCards){
                               const current=draftCards(found);
                               const remove=removeDraftControl(card);
                               if(!stillBound()||!sameFiles()||val(field)!==oldText||current.some(n=>!oldCards.includes(n)))return 'DWD_DRAFT_CHANGED';
                               if(!current.includes(card)||!remove?.isConnected||Date.now()>=until)return 'DWD_DRAFT_CLEAR_UNAVAILABLE';
                               remove.click();
                               do {
                                   await new Promise(r=>setTimeout(r,80));
                                   if(!stillBound()||!sameFiles()||val(field)!==oldText||draftCards(found).some(n=>!oldCards.includes(n)))return 'DWD_DRAFT_CHANGED';
                               } while(draftCards(found).includes(card)&&Date.now()<until);
                               if(draftCards(found).includes(card))return 'DWD_DRAFT_CLEAR_UNAVAILABLE';
                           }
                           if(!stillBound()||!sameFiles()||val(field)!==oldText)return 'DWD_DRAFT_CHANGED';
                           for(const input of inputFiles()){
                               input.value='';
                               input.dispatchEvent(new Event('input',{bubbles:true,composed:true}));
                               input.dispatchEvent(new Event('change',{bubbles:true,composed:true}));
                           }
                           if(!stillBound()||val(field)!==oldText)return 'DWD_DRAFT_CHANGED';
                           if(draftFilesPresent(null))return 'DWD_DRAFT_CLEAR_UNAVAILABLE';
                           if(oldText)writeDraftText(field,'');
                           if(!stillBound()||val(field))return 'DWD_DRAFT_CLEAR_UNAVAILABLE';
                           delete window.__dailyWorkDeskDeepSeekDraft;
                           return oldText||oldCards.length||oldFiles.size?'DWD_OLD_DRAFT_CLEARED':'DWD_DRAFT_CLEARED';
                       },{field,target:v.target,deadline:v.deadline});
                       replacedDraft=cleared==='DWD_OLD_DRAFT_CLEARED';
                       if(!replacedDraft&&cleared!=='DWD_DRAFT_CLEARED')return cleared;
                       const fillBody=()=>p.evaluate(({v,field})=>{
                           COMPOSER
                           if(Date.now()>=v.deadline)return 'DWD_UPLOAD_DEADLINE';
                           if(![v.target,v.target+'/'].includes(location.href))return 'DWD_BOUNDARY_CHANGED';
                           if(editors.length!==1||editors[0]!==field||pending())return 'DWD_DRAFT_CHANGED';
                           const own=window.__dailyWorkDeskDeepSeekDraft;
                           if(v.hasFiles?(own?.attempt!==v.attempt||own.editor!==field||!own.scope.isConnected):attached)
                               return 'DWD_DRAFT_CHANGED';
                           const existing=val(field);
                           if(existing)return v.hasFiles&&existing===v.text?'DWD_BODY_READY':'DWD_DRAFT_CHANGED';
                           if(v.text)writeDraftText(field,v.text);
                           return val(field)===v.text?'DWD_BODY_READY':'DWD_NOT_CLICKED';
                       },{v:{target:v.target,attempt:v.attempt,text:v.text,hasFiles:!!v.files.length,deadline:v.deadline},field});
                       if(v.files.length){
                           const start=await p.evaluate(v=>{
                               COMPOSER
                               if(Date.now()>=v.deadline)return 'DWD_UPLOAD_DEADLINE';
                               if(![v.target,v.target+'/'].includes(location.href)||editors.length!==1||
                                  send.length!==1||pending())return 'DWD_DRAFT_CHANGED';
                               if(val(editors[0])||attached)return 'DWD_DRAFT_CHANGED';
                               const scope=attachmentScope(editors[0],send[0]), inputs=attachmentInputs(scope,v.files);
                               if(inputs.length!==1)return 'DWD_UPLOAD_UNAVAILABLE';
                               const input=inputs[0], files=new DataTransfer();
                               for(const f of v.files){
                                   const data=Uint8Array.from(atob(f.bytes),c=>c.charCodeAt(0));
                                   if(data.length!==f.size)return 'DWD_UPLOAD_UNAVAILABLE';
                                   files.items.add(new File([data],f.name,{type:f.type}));
                               }
                               window.__dailyWorkDeskDeepSeekDraft={attempt:v.attempt,editor:editors[0],scope,
                                   beforeImages:new Map([...scope.querySelectorAll('img')].map(n=>[n,localImageSrc(n)]))};
                               input.files=files.files;
                               if(input.files.length!==v.files.length || [...input.files].some((f,i)=>
                                    f.name!==v.files[i].name||f.size!==v.files[i].size))return 'DWD_UPLOAD_UNCONFIRMED';
                               window.__dailyWorkDeskDeepSeekDraft.input=input;
                               window.__dailyWorkDeskDeepSeekDraft.selected=[...input.files];
                               input.dispatchEvent(new Event('input',{bubbles:true,composed:true}));
                               input.dispatchEvent(new Event('change',{bubbles:true,composed:true}));
                               return 'DWD_UPLOAD_SELECTED';
                           },v);
                           if(start!=='DWD_UPLOAD_SELECTED')return start;
                           // File selection often renders the card before DeepSeek enables Send.
                           // Enter the exact body now so the composer can reach its ready state.
                           if(!bound())return 'DWD_BOUNDARY_CHANGED';
                           const body=await fillBody();
                           if(body!=='DWD_BODY_READY')return body;
                           let readyAt=null,lastState='DWD_UPLOAD_UNCONFIRMED';
                           while(Date.now()<v.deadline){
                               if(!bound())return 'DWD_BOUNDARY_CHANGED';
                               const state=await p.evaluate(async v=>{
                                   COMPOSER
                                   const own=window.__dailyWorkDeskDeepSeekDraft;
                                   if(own?.attempt!==v.attempt||editors.length!==1||editors[0]!==own.editor||
                                      !own.scope.isConnected||pending()||v.text!==val(own.editor))return 'DWD_DRAFT_CHANGED';
                                   const initial=attachmentState(own.scope,v.files);
                                   if(initial==='DWD_UPLOAD_UNCONFIRMED')await authenticateDraftImages(own.scope,own);
                                   const state=initial==='DWD_UPLOAD_UNCONFIRMED'?attachmentState(own.scope,v.files):initial;
                                   if(state==='DWD_UPLOAD_READY'&&!sendReady(send.length===1?send[0]:null))return 'DWD_SEND_UNAVAILABLE';
                                   return state;
                               },{attempt:v.attempt,text:v.text,files:v.files.map(f=>({name:f.name}))});
                               if(state==='DWD_DRAFT_CHANGED'||state==='DWD_UPLOAD_FAILED')return state;
                               lastState=state;
                               readyAt=state==='DWD_UPLOAD_READY'?(readyAt??Date.now()):null;
                               if(readyAt!==null&&Date.now()-readyAt>=v.settle)break;
                               await new Promise(r=>setTimeout(r,350));
                           }
                           if(Date.now()>=v.deadline)return ['DWD_UPLOAD_UNCONFIRMED','DWD_SEND_UNAVAILABLE'].includes(lastState)
                               ? lastState : 'DWD_UPLOAD_DEADLINE';
                       } else {
                           if(!bound())return 'DWD_BOUNDARY_CHANGED';
                           const body=await fillBody();
                           if(body!=='DWD_BODY_READY')return body;
                       }
                   } finally { await editor.dispose(); }
                   if(!bound())return 'DWD_BOUNDARY_CHANGED';
                   // Re-find the button after reactive rendering. Click once, on the current control.
                   return await p.evaluate(v=>{
                       if(![v.target,v.target+'/'].includes(location.href))return 'DWD_BOUNDARY_CHANGED';
                       COMPOSER
                       if(Date.now()>=v.deadline)return 'DWD_UPLOAD_DEADLINE';
                       if(editors.length!==1||val(editors[0])!==v.text||pending())return 'DWD_DRAFT_CHANGED';
                       if(v.files.length){
                           const own=window.__dailyWorkDeskDeepSeekDraft;
                           if(own?.attempt!==v.attempt||editors[0]!==own.editor||!sameAttachmentSelection(own,v.files))
                               return 'DWD_DRAFT_CHANGED';
                           const state=attachmentState(own.scope,v.files);
                           if(state!=='DWD_UPLOAD_READY')return state==='DWD_UPLOAD_FAILED'?state:'DWD_UPLOAD_UNCONFIRMED';
                       } else if(attached) return 'DWD_DRAFT_CHANGED';
                       const b=send.length===1 ? send[0] : null;
                       if(!sendReady(b))return 'DWD_SEND_UNAVAILABLE';
                       b.click();
                       return 'DWD_CLICKED';
                   },v);
                }"""
                # Separate preparation transport from the only operation that can click.
                boundary = "                   // Re-find the button after reactive rendering. Click once, on the current control."
                prepare_op, click_tail = operation.split(boundary, 1)
                prepare_op += "return replacedDraft?'DWD_PREPARED_AFTER_DRAFT_CLEAR':'DWD_PREPARED';}"
                click_op = operation.split("                   const editor", 1)[0] + boundary + click_tail
                meta = json.dumps({**json.loads(payload), "files": [{"name": f["name"]} for f in files]}, ensure_ascii=True)
                def submit(op, values, timeout):
                    script = re.sub(r"(?m)^[ \t]*COMPOSER$", lambda _: DEEPSEEK_COMPOSER, op)
                    return reader.tool("browser_run_code_unsafe", {"code": script.replace("PAYLOAD", values, 1)}, timeout=timeout)
                # Browser work must expire before the broker/client deadline,
                # with enough time left to emit a no-click result or make the one click.
                prep_budget = deepseek_prepare_budget(req["deadline"], bool(files))
                if not prep_budget:
                    return dict(result, Code="DWD_NOT_CLICKED", Detail="prepare-budget-exhausted")
                prep_payload = json.dumps({**json.loads(payload),
                                           "deadline": (time.time() + max(0.1, prep_budget - 2)) * 1000}, ensure_ascii=True)
                try:
                    raw = submit(prepare_op, prep_payload, prep_budget)
                except (RuntimeError, TimeoutError, OSError, EOFError, BrowserActionError) as exc:
                    self.tabs.reconcile_operation_error(sys.modules[__name__], group, exc)
                    return dict(result, Code="DWD_NOT_CLICKED", Detail="pre-click-transport-" + type(exc).__name__)
                prepared = raw.split("### Ran", 1)[0] if isinstance(raw, str) else ""
                after_clear = '"DWD_PREPARED_AFTER_DRAFT_CLEAR"' in prepared
                if not after_clear and '"DWD_PREPARED"' not in prepared:
                    state = deepseek_click_outcome(raw)
                    return dict(result, Code=state if state not in ("DWD_CLICKED", "DWD_CLICK_UNKNOWN") else "DWD_NOT_CLICKED",
                                Detail="attachment-or-composer-not-ready" if files else "composer-not-ready")
                if req["deadline"] - time.time() <= 2:
                    return dict(result, Code="DWD_NOT_CLICKED", Detail="click-budget-exhausted")
                try:
                    raw = submit(click_op, meta, min(8, req["deadline"] - time.time() - 1))
                except (RuntimeError, TimeoutError, OSError, EOFError, BrowserActionError) as exc:
                    self.tabs.reconcile_operation_error(sys.modules[__name__], group, exc)
                    return dict(result, Code="DWD_CLICK_UNKNOWN",
                                Detail=("attachments-ready-" if files else "composer-ready-") + "click-transport-" + type(exc).__name__)
                return dict(result, Code=deepseek_click_outcome(raw),
                            Detail=("old-draft-cleared-" if after_clear else "") +
                            ("attachments-ready-click-stage" if files else "composer-ready-click-stage"))
            if baseline is None:
                guard = "if(![" + json.dumps(target) + "," + json.dumps(target + "/") + "].includes(location.href))return false;"
                raw = reader.tool("browser_evaluate", {"function": "()=>{" + guard + DEEPSEEK_COMPOSER +
                    "return editors.length===1&&!pending()&&send.length===1&&(" +
                    ("true" if prepare else "!val(editors[0])&&!attached") + ");}"})
                ready = deepseek_json_result(raw) is True and not observed.get("active") and not observed.get("excludedPartial")
                return dict(result, Code="ready" if ready else "composer-not-ready", UserIds=user_ids)
            native = req.get("native")
            # Trusted only from the local workbench authorization response, never the browser.
            clicked = req.get("clickConfirmed") is True or req.get("receiptLookup") is True
            attempt = req["attempt"]
            paired = None
            if clicked and not native:
                # An already-clicked ticket is reconciled only by bounded read-only
                # rechecks. Temporary row keys can be missing/replaced; the exact
                # question/answer pair, never a raw key frontier, decides delivery.
                if not deepseek_receipt_recheck_allowed(attempt, self.click_rechecks):
                    return dict(result, Code="receipt-recheck-pending")
                paired = deepseek_clicked_history_pair(observed, expected, names, baseline, native)
                if paired is not None:
                    if deepseek_verify_direct_pair(self.reply_stability, attempt, paired, time.monotonic()):
                        return dict(result, Code="reply-verified", **paired)
                    return dict(result, Code="reply-verified-pending", Question=paired["Question"],
                                Detail="waiting-for-stable-answer")
            if not native:
                if not clicked:
                    return dict(result, Code="receipt-unconfirmed", Detail="click-unconfirmed")
                if observed.get("deepseekPageRows"):
                    native = deepseek_virtual_delivery(rows, baseline, expected, names)
                    if native is None:
                        return dict(result, Code="receipt-unconfirmed", Detail="unique-new-user-not-matched")
                else:
                    if user_ids[:len(baseline)] != baseline or len(user_ids) != len(baseline) + 1:
                        return dict(result, Code="receipt-unconfirmed", Detail="user-baseline")
                    native = user_ids[-1]
            prompts = [row for row in rows if row.get("Author") == "用户" and row.get("Id") == native]
            if len(prompts) != 1 or not web_prompt_matches(prompts[0], expected, names):
                if clicked and deepseek_receipt_recheck_allowed(attempt, self.click_rechecks):
                    paired = deepseek_clicked_history_pair(observed, expected, names, baseline, native)
                    if paired is not None:
                        signature = (observed.get("pageEpoch"), paired["Question"], paired["AnswerId"],
                                     sha256(paired["Answer"].encode("utf-8")).hexdigest())
                        before = self.reply_stability.get(attempt)
                        if before is None or before[0] != signature:
                            self.reply_stability[attempt] = (signature, time.monotonic())
                            return dict(result, Code="reply-verified-pending", Question=paired["Question"],
                                        Detail="waiting-for-stable-answer")
                        if time.monotonic() - before[1] >= 4:
                            return dict(result, Code="reply-verified", Question=paired["Question"],
                                        AnswerId=paired["AnswerId"], Answer=paired["Answer"])
                return dict(result, Code="receipt-unconfirmed", Detail="question-not-matched")
            result.update(Code="question-verified", Question=native)
            if observed.get("deepseekPageRows"):
                # A rendered row key is local evidence, not a native API ID.
                # The click can survive a session interruption in the workbench receipt.
                # Preserve the unchanged baseline, adjacent reply and two-poll stability checks.
                a = deepseek_virtual_reply(rows,native,baseline,clicked,observed.get("active") or observed.get("excludedPartial"))
                attempt=req["attempt"]
                if a is None:
                    self.reply_stability.pop(attempt,None)
                    if observed.get("active"):
                        result["Detail"] = "page-active"
                    elif observed.get("excludedPartial"):
                        result["Detail"] = "page-partial"
                    else:
                        result["Detail"] = "adjacent-answer-not-matched"
                    return result
                value=a.get("Markdown") or a["Text"]
                sig=(observed.get("pageEpoch"),a["Id"],sha256(value.encode()).hexdigest())
                before=self.reply_stability.get(attempt)
                if before is None or before[0]!=sig:
                    self.reply_stability[attempt]=(sig,time.monotonic())
                    result["Detail"] = "waiting-for-stable-answer"
                elif time.monotonic()-before[1]>=4:
                    result.update(Code="reply-verified",AnswerId=a["Id"],Answer=value)
                return result
            pairs = deepseek_receipt_evidence(observed)["VerifiedPairs"]
            matches = [p["ReplyId"] for p in pairs if p["PromptId"] == native]
            if len(matches) == 1:
                answer = [row for row in rows if row.get("Author") == "DeepSeek" and row.get("Id") == matches[0]]
                if len(answer) == 1:
                    result.update(Code="reply-verified", AnswerId=matches[0], Answer=answer[0].get("Text"))
            return result
        except BrowserNotRunning as exc:
            return dict(result, Code=str(exc))
        except MemberReconnectRequired as exc:
            self.tabs.reconcile_operation_error(sys.modules[__name__], group, exc)
            return dict(result, Code="task-tab-approval-required", Detail="extension-reconnect-required")
        except (RuntimeError, TimeoutError, OSError, EOFError) as exc:
            self.tabs.reconcile_operation_error(sys.modules[__name__], group, exc)
            # Never retry a potentially clicked send here; the worker checks the saved baseline.
            return dict(result, Code="connection-unavailable",
                        Detail=("page-" if reader is not None else "attach-") + type(exc).__name__)
        except (ValueError, TypeError, KeyError, IndexError, BrowserActionError, ConfigurationError, MemberReconnectRequired):
            return dict(result, Code="connection-unverified")



class DeepSeekBrokerLane:
    def __init__(self, config, profile, executable):
        from collections import deque
        from threading import Condition, Thread
        self.adapter = DeepSeekDailyDelivery(config, profile)
        self.executable = executable
        # FIX 2026-12-07: the single browser connection stays serial, but prepare/send
        # work (send/observe/attach/probe) outranks background history polling. A history
        # request yields while any prepare is queued or running, instead of monopolising
        # the lane and starving a pending send with browser-session-busy.
        self._urgent = deque()
        self._history = deque()
        self._cv = Condition()
        self._running = None
        self.sent_attempts = {}
        self._log_path = self._lane_log_path()
        Thread(target=self.loop, daemon=True, name="deepseek-browser-lane").start()

    def _lane_log_path(self):
        base = Path(__file__).resolve().parent.parent
        env_dir = os.environ.get("DWD_DATA_DIRECTORY")
        if env_dir and not base.is_dir():
            base = Path(env_dir)
        try:
            base.mkdir(parents=True, exist_ok=True)
            return base / "deepseek-broker-lane.log"
        except Exception:
            return Path(os.environ.get("TEMP", ".")) / "deepseek-broker-lane.log"

    def _trace(self, stage, message, lane, detail=""):
        # De-identified: only local work/attempt ids, mode, lane, stage and timing.
        # Never writes the target URL, page text, message body or patient data.
        try:
            work = message.get("workId", "?") if isinstance(message, dict) else "?"
            mode = message.get("mode", "?") if isinstance(message, dict) else "?"
            attempt = message.get("attempt", "-") if isinstance(message, dict) else "-"
            stamp = time.strftime("%Y-%m-%dT%H:%M:%S", time.localtime())
            with self._log_path.open("a", encoding="utf-8") as stream:
                stream.write("%s %s lane=%s stage=%s mode=%s attempt=%s %s\n" % (
                    stamp, work, lane, stage, mode, attempt, detail))
        except Exception:
            pass

    def offer(self, client, message):
        mode = message.get("mode") if isinstance(message, dict) else None
        urgent = mode in ("send", "observe", "attach", "probe")
        with self._cv:
            if not urgent and (self._urgent or self._running is not None):
                self._trace("offer", message, "history", "result=yield")
                return False
            queue = self._urgent if urgent else self._history
            lane = "prepare" if urgent else "history"
            if len(queue) >= (4 if urgent else 1):
                self._trace("offer", message, lane, "result=full")
                return False
            queue.append((client, message))
            self._trace("offer", message, lane, "result=queued depth=%d" % len(queue))
            self._cv.notify()
            return True

    def loop(self):
        while True:
            with self._cv:
                while not self._urgent and not self._history:
                    self._cv.wait()
                if self._urgent:
                    client, message = self._urgent.popleft()
                    lane = "prepare"
                else:
                    client, message = self._history.popleft()
                    lane = "history"
                self._running = lane
            started = time.monotonic()
            self._trace("dequeued", message, lane, "depth-urgent=%d depth-history=%d" % (
                len(self._urgent), len(self._history)))
            try:
                result = self.handle(message)
                code = result.get("Code", "?") if isinstance(result, dict) else "?"
            except Exception as exc:
                # Guardrail: one unexpected exception must never kill the single lane thread.
                self._trace("handle-exception", message, lane, "type=%s" % type(exc).__name__)
                result = {"Thread": message.get("target"), "Code": "browser-session-lane-error"}
                code = "browser-session-lane-error"
            finally:
                with self._cv:
                    self._running = None
                    self._cv.notify()
            self._trace("done", message, lane, "code=%s elapsed=%.2fs" % (code, time.monotonic() - started))
            with client:
                try:
                    client.send_bytes(json.dumps(result, ensure_ascii=True).encode())
                except (EOFError, OSError):
                    pass

    def handle(self, message):
        target = message.get("target")
        result = {"Thread": target, "Code": "workbench-authorization-unverified"}
        try:
            if message.get("provider") != "DeepSeek":
                return dict(result, Code="provider-not-supported")
            work, attempt, mode = (message[k] for k in ("workId", "attempt", "mode"))
            deadline = message["deadline"]
            def current():
                return type(deadline) in (int, float) and 0 < deadline - time.time() <= (52 if mode == "send" else 24)
            if not current():
                return dict(result, Code="browser-session-deadline")
            check_target("DeepSeek", target)
            if not re.fullmatch(r"[A-Za-z0-9_-]{1,60}", work) or mode not in ("send", "observe", "probe", "attach", "history"):
                return result
            patterns = {"send": r"work-[a-f0-9]{32}", "observe": r"work-[a-f0-9]{32}",
                        "attach": r"[a-f0-9]{32}", "probe": r"-", "history": r"-"}
            if not re.fullmatch(patterns[mode], attempt):
                return result
            now = time.monotonic()
            self.sent_attempts = {k:t for k,t in self.sent_attempts.items() if now - t < 3600}
            if mode == "send" and attempt in self.sent_attempts:
                return dict(result, Code="already-attempted")
            verify = subprocess.run([self.executable, "--deepseek-direct-session", work, target, attempt, mode],
                                    capture_output=True, check=True, timeout=12,
                                    creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            req = json.loads(verify.stdout.decode("utf-8-sig"))
            if (req.get("target") != target or req.get("workId") != work or
                    req.get("group") != "DailyWorkDesk-DeepSeek-" + (bot_scope(req) or work)):
                return result
            if not current():
                return dict(result, Code="browser-session-deadline")
            if mode == "send":
                if req.get("send") is not True or req.get("baseline") is None or req.get("attempt") != attempt:
                    return result
                self.sent_attempts[attempt] = now
            elif req.get("send") is True:
                return result
            if (mode == "history") != (req.get("history") is True):
                return result
            # FIX 2026-12-07: use the local 'deadline' parsed from message above.
            # 'command' only exists in serve_deepseek(), never in this method; the old
            # expression raised NameError on every valid request and killed the lane thread.
            result = self.adapter.run(target, dict(req, deadline=deadline))
            # Retire the broker's local duplicate guard only with the same
            # pre-click proof the durable worker requires. Ambiguous replies keep it.
            if mode == "send" and result.get("Code") in DEEPSEEK_PROVEN_NO_CLICK:
                self.sent_attempts.pop(attempt, None)
            return result
        except (OSError, RuntimeError, ValueError, KeyError, TypeError, ConfigurationError, subprocess.SubprocessError):
            return result


def serve_deepseek(config, profile, executable):
    """Workbench client; closing stdin never closes Chrome or the broker."""
    for line in sys.stdin:
        target = None
        try:
            incoming = json.loads(line)
            target, work = incoming["target"], incoming["workId"]
            check_target("DeepSeek", target)
            command = incoming["deepSeekDirect"]
            attempt = command["attempt"]
            mode = ("history" if command.get("history") is True else "attach" if command.get("attach") is True else "probe" if attempt == "-" else
                    "send" if command.get("send") is True else "observe")
            with connect_browser_session(config, profile, executable) as client:
                client.send_bytes(json.dumps({"provider": "DeepSeek", "workId": work, "target": target,
                                             "attempt": attempt, "mode": mode,
                                             "deadline": time.time() + (47 if mode == "send" else 19)}).encode())
                if not client.poll(48 if mode == "send" else 20):
                    raise TimeoutError("browser broker did not reply")
                result = json.loads(client.recv_bytes(64 * 1024 * 1024))
                if not isinstance(result, dict):
                    raise ValueError("browser broker returned unknown result")
        except (OSError, RuntimeError, EOFError, ValueError, KeyError, TypeError, ConfigurationError):
            result = {"Thread": target, "Code": "browser-session-unavailable"}
        print(json.dumps(result, ensure_ascii=True), flush=True)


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
                    closed = close_bound_tabs(selected_profile, model, target, require_idle=model == "Gemini")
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
                    if request.get("openDaily") and request.get("userNavigation"):
                        check_target(model, target)
                        # Explicit navigation does not depend on the background extension group.
                        # Verify one exact match before focusing; never close, send, or retry an uncertain open.
                        hit = daily_tab_operation(str(daily_profile), model, target, 30,
                                                  activate=True, auto_foreground=True,
                                                  detail=True, exhaustive=True, keep_activated=True)
                        if hit.get("Activated") and hit.get("Found") == 1:
                            status = "已显示日常 Chrome 原对话"
                            reply = {"Thread": target, "State": status, "Messages": []}
                        elif hit.get("Found", 0) > 0:
                            raise ModelUnavailable("未能核对并显示唯一绑定原页，未新开标签。")
                        else:
                            status = "daily-original-tab-absent"
                            reply = {"Thread": target, "State": status, "Messages": []}
                    else:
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
                        command_status = "工作台等待重新连接常驻 Gemini 会话"
                        reply = registered_upload_reply(request, command_status, "connection-unavailable")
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


def binding_preflight_state(count):
    if count == 0:
        return "binding-page-absent"
    if count == 1:
        return "binding-page-unmanaged"
    return "binding-page-duplicate"


def inspect_binding_preflight(profile, target, auto_foreground=False, exhaustive=False, background_only=False):
    """Read-only, reproducible binding check.

    The bound conversation is matched by its exact URL (CDP /json/list or the
    address bar read by WINDOW_TAB_REPAIR.IsTarget), never by a window title.
    """
    result = {"Target": target, "Profile": os.path.abspath(profile),
              "UrlVerified": False, "BoundTabCount": None,
              "State": "binding-inventory-unavailable", "Inventory": None,
              "AutoForeground": False, "ForegroundRestore": "not-needed", "Detail": ""}
    try:
        pages = chrome_page_inventory(profile, approval_timeout=25)
        count = sum(page.get("type") == "page" and
                    same_gemini_conversation(page.get("url", ""), target) for page in pages)
        result["Inventory"] = "cdp"
        result["UrlVerified"] = True
    except (OSError, ValueError):
        if background_only or not is_default_chrome(profile):
            result["Detail"] = ("没有可核实整个 Chrome 环境的后台清单；未切换前台标签" if background_only else
                                "浏览器配置不是日常 Chrome，可见标签清点不适用")
            return result
        try:
            detail = daily_tab_operation(profile, "Gemini", target, 14, inspect=True,
                                         auto_foreground=auto_foreground, detail=True, exhaustive=exhaustive)
        except (ModelUnavailable, OSError, RuntimeError, ValueError,
                subprocess.TimeoutExpired) as exc:
            result["Detail"] = str(exc)[:300]
            return result
        count = detail.get("Found")
        result["Inventory"] = "visible-uia-exhaustive" if exhaustive else "visible-uia"
        result["UrlVerified"] = True
        result["AutoForeground"] = bool(detail.get("AutoForeground"))
        # The PowerShell script restores the previous foreground window in its
        # finally block, but skips it if the operator switched windows meanwhile.
        result["ForegroundRestore"] = "attempted-best-effort" if result["AutoForeground"] else "not-needed"
    result["BoundTabCount"] = count
    result["State"] = binding_preflight_state(count)
    return result


def bound_gemini_control(profile, target, expected_endpoint=None):
    """Read-only proof from the full Chrome target list, an exact native target
    and its current document. Extension-group indexes are not native identities."""
    check_target("Gemini", target)
    try:
        endpoint = profile_debug_endpoint(profile)
        if expected_endpoint is not None and endpoint != expected_endpoint:
            return None
        host = urlsplit(endpoint).netloc
        def targets():
            return [p for p in local_debug_json(host, "/json/list") if p.get("type") == "page" and
                    same_gemini_conversation(p.get("url", ""), target)]
        pages = targets()
        if len(pages) != 1 or not re.fullmatch(r"[0-9a-fA-F]{32}", pages[0].get("id", "")):
            return None
        page = pages[0]
        if page["url"] not in (target, target + "/"):
            return None
        _, epoch = ExistingConversationTab(profile).read(page["url"],
            "()=>String(performance.timeOrigin)", exact=True, page_id=page["id"])
        if not isinstance(epoch, str) or not re.fullmatch(r"[0-9]{10,16}(?:\.[0-9]{1,8})?", epoch):
            return None
        after = targets()
        if profile_debug_endpoint(profile) != endpoint or len(after) != 1 or after[0].get("id") != page["id"] or after[0].get("url") != page["url"]:
            return None
        return {"TabId": page["id"], "BrowserSession": urlsplit(endpoint).path.rsplit("/", 1)[-1], "DocumentEpoch": epoch,
                "Target": target, "Source": "full-cdp-and-exact-native-target"}
    except (OSError, ValueError, TabNotObservable, RuntimeError, AttributeError, KeyError, TypeError):
        return None


def maintain_binding_singleton_cdp(profile, target, tracking_directory):
    """Operate only from the verified CDP inventory, never close the retained conversation."""
    check_target("Gemini", target)
    result = inspect_binding_preflight(profile, target)
    if result["Inventory"] != "cdp" or not result["UrlVerified"]:
        return result
    try:
        endpoint = profile_debug_endpoint(profile)
        host = urlsplit(endpoint).netloc
        def exact():
            if profile_debug_endpoint(profile) != endpoint:
                raise ModelUnavailable("原 Chrome 调试实例已变化，停止操作")
            rows = local_debug_json(host, "/json/list")
            if not isinstance(rows, list):
                raise ModelUnavailable("Chrome 未提供可核实的标签清单")
            return [p for p in rows if p.get("type") == "page" and same_gemini_conversation(p.get("url", ""), target)]
        pages = exact()
        if len(pages) != result["BoundTabCount"]:
            raise ModelUnavailable("标签清单已变化，未打开或关闭页面")
        if not pages:
            shared_gemini_page(profile, target, endpoint, tracking_directory, consolidate=False)
        elif len(pages) > 1:
            tabs = ExistingConversationTab(profile)
            addresses = {p["id"]: p["url"] for p in pages}
            if any(url not in (target, target + "/") for url in addresses.values()):
                raise ModelUnavailable("至少一个原页有额外地址参数，保留所有标签")
            observed = {key: tabs.read(url, RESTORED_VIEW, exact=True, page_id=key)[1]
                        for key, url in addresses.items()}
            retain = max(observed, key=lambda key: bool(observed[key] and observed[key]["focused"]))
            if not all(value and value.get("idle") and value["history"] == observed[retain]["history"]
                       for value in observed.values()):
                raise ModelUnavailable("无法核实全部原页均空闲、无草稿或附件且历史完全相同，保留所有标签")
            for key, url in addresses.items():
                if key == retain:
                    continue
                current = {page["id"] for page in exact()}
                if key not in current or retain not in current or current - set(addresses):
                    raise ModelUnavailable("标签清单已变化，停止进一步关闭")
                if (tabs.read(addresses[retain], RESTORED_VIEW, exact=True, page_id=retain)[1] != observed[retain] or
                        tabs.read(url, RESTORED_VIEW, exact=True, page_id=key)[1] != observed[key]):
                    raise ModelUnavailable("原页状态已变化，停止进一步关闭")
                tabs.read(url, RESTORED_VIEW, exact=True, page_id=key, close_if=observed[key])
        for attempt in range(9):
            latest = inspect_binding_preflight(profile, target)
            if latest["Inventory"] != "cdp" or profile_debug_endpoint(profile) != endpoint:
                raise ModelUnavailable("操作后 Chrome 实例或核对入口变化")
            if latest["BoundTabCount"] == 1:
                return latest
            if attempt < 8:
                time.sleep(0.35)
        latest["Detail"] = "尚未核实唯一原页，不要在回执未明时重复打开"
        return latest
    except (OSError, ValueError, RuntimeError, subprocess.TimeoutExpired) as exc:
        failure = inspect_binding_preflight(profile, target)
        failure["Detail"] = str(exc)[:300]
        return failure


def run_binding_preflight(target, profile, *flags):
    result = inspect_binding_preflight(profile, target, "--auto-foreground" in flags, "--exhaustive" in flags, "--background-only" in flags)
    if "--control-proof" in flags and result["Inventory"] == "cdp" and result["BoundTabCount"] == 1:
        result["ControlProof"] = bound_gemini_control(profile, target)
    print(json.dumps(result, ensure_ascii=True), flush=True)


if __name__ == "__main__":
    if sys.argv[1:2] == ["--gemini-session"]:
        run_gemini_session(*sys.argv[2:])
    elif sys.argv[1:2] == ["--deepseek-local-session"]:
        serve_deepseek(*sys.argv[2:])
    elif sys.argv[1:2] == ["--gemini-usage"]:
        print(json.dumps(read_gemini_usage(*sys.argv[2:6]), allow_nan=False))
    elif sys.argv[1:2] == ["--gpt-balance"] and len(sys.argv) == 3:
        print(json.dumps(GptBillingReader.read(sys.argv[2]), allow_nan=False))
    elif sys.argv[1:2] == ["--backend-version-probe"]:
        config, profile, executable = sys.argv[2:5]
        try:
            with connect_browser_session(config, profile, executable) as client:
                client.send_bytes(json.dumps({"kind": "version-probe"}).encode())
                if not client.poll(5):
                    print(json.dumps({"Kind": "version-probe", "ModuleHash": None}))
                else:
                    reply = json.loads(client.recv_bytes(4096))
                    print(json.dumps({"Kind": "version-probe", "ModuleHash": reply.get("ModuleHash")}))
        except Exception:
            print(json.dumps({"Kind": "version-probe", "ModuleHash": None}))
    elif sys.argv[1:2] == ["--backend-version-health"]:
        # Independent read-only health: never starts a backend, never opens Chrome.
        config, profile, executable = sys.argv[2:5]
        try:
            print(json.dumps(readonly_version_probe(config, profile, executable), ensure_ascii=True))
        except Exception as exc:
            print(json.dumps({"Status": "absent", "ModuleHash": None, "Error": type(exc).__name__}, ensure_ascii=True))
    elif sys.argv[1:2] == ["--binding-preflight"]:
        run_binding_preflight(*sys.argv[2:])
    elif sys.argv[1:2] == ["--binding-singleton-cdp"]:
        target, profile, tracking = sys.argv[2:]
        print(json.dumps(maintain_binding_singleton_cdp(profile, target, tracking), ensure_ascii=True), flush=True)
    else:
        serve(*sys.argv[1:])

# Rendering adapter: 312FE9DCA0E0598FDBD90A9B7E537E5FC1EAC2CCA48F8FEE50FA45692D997905
