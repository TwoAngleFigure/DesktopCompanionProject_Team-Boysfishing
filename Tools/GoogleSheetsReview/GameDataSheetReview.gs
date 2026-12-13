/* GameData review gateway. Deploy this project twice: API as owner, login as visitor. */
const DATA_TABS = ['ItemData_Fish', 'BattleFishData', 'ItemData_Equipment',
  'ItemData_Materials', 'ShopProducts', 'EquipmentOptionPool', 'EquipmentUpgrades'];

function config_() {
  const p = PropertiesService.getScriptProperties();
  ['SPREADSHEET_ID', 'TEAM_EMAILS', 'PROPOSAL_FOLDER_ID'].forEach(k => {
    if (!p.getProperty(k)) throw new Error('설정 필요: ' + k);
  });
  return p;
}
function hash_(value) {
  return Utilities.computeDigest(Utilities.DigestAlgorithm.SHA_256, String(value), Utilities.Charset.UTF_8)
    .map(b => ('0' + (b & 255).toString(16)).slice(-2)).join('');
}
function member_(email) {
  const team = config_().getProperty('TEAM_EMAILS').split(/[;,\s]+/).map(x => x.toLowerCase());
  if (!email || team.indexOf(email.toLowerCase()) < 0) throw new Error('등록된 팀 계정이 아닙니다.');
  return email.toLowerCase();
}
function json_(value) {
  return ContentService.createTextOutput(JSON.stringify(value)).setMimeType(ContentService.MimeType.JSON);
}

// The visitor deployment authenticates through Google's browser session. The API never trusts a client email.
function doGet(e) {
  try {
    const active = Session.getActiveUser().getEmail();
    const effective = Session.getEffectiveUser().getEmail();
    if (!active || active.toLowerCase() !== effective.toLowerCase())
      throw new Error('로그인용 배포 URL을 사용하세요. 실행 사용자는 웹 앱에 액세스하는 사용자여야 합니다.');
    const email = member_(active);
    const redirect = String(e.parameter.redirect || '');
    const state = String(e.parameter.state || '');
    const challenge = String(e.parameter.challenge || '');
    if (!/^http:\/\/127\.0\.0\.1:\d{1,5}\/$/.test(redirect) || !/^[a-f0-9]{32}$/.test(state) || !/^[a-f0-9]{64}$/.test(challenge))
      throw new Error('잘못된 로그인 요청입니다.');
    const code = Utilities.getUuid() + Utilities.getUuid();
    PropertiesService.getScriptProperties().setProperty('code:' + hash_(code),
      JSON.stringify({email: email, challenge: challenge, expires: Date.now() + 120000}));
    const link = redirect + '?code=' + encodeURIComponent(code) + '&state=' + state;
    return HtmlService.createHtmlOutput('<h2>팀 계정 확인 완료</h2><p>Unity로 돌아가 로그인을 마치세요.</p>' +
      '<a target="_top" href="' + link.replace(/&/g, '&amp;') + '">Unity로 돌아가기</a>');
  } catch (err) {
    return HtmlService.createHtmlOutput('<h2>로그인 실패</h2><p>' + String(err.message).replace(/[<>&]/g, '') + '</p>');
  }
}

function doPost(e) {
  releaseSource_();
  const lock = LockService.getScriptLock();
  let locked = false;
  try {
    if (!e.postData || e.postData.contents.length > 1000000) throw new Error('요청 크기를 확인하세요.');
    const request = JSON.parse(e.postData.contents);
    lock.waitLock(30000); locked = true;
    const props = config_();
    // Expired login codes/sessions do not accumulate in Script Properties.
    const all = props.getProperties();
    Object.keys(all).filter(k => /^(code|session):/.test(k)).forEach(k => {
      if (JSON.parse(all[k]).expires < Date.now()) props.deleteProperty(k);
    });
    if (request.action === 'exchange') {
      const key = 'code:' + hash_(request.code || '');
      const raw = props.getProperty(key);
      const code = raw && JSON.parse(raw);
      if (!code || code.expires < Date.now() || hash_(request.verifier || '') !== code.challenge)
        throw new Error('로그인 코드가 잘못됐거나 만료됐습니다.');
      props.deleteProperty(key);
      const token = Utilities.getUuid() + Utilities.getUuid();
      props.setProperty('session:' + hash_(token), JSON.stringify({email: member_(code.email), expires: Date.now() + 3600000}));
      return json_({ok: true, data: {token: token, email: code.email}});
    }
    const raw = props.getProperty('session:' + hash_(request.token || ''));
    const session = raw && JSON.parse(raw);
    if (!session || session.expires < Date.now()) throw new Error('로그인이 만료됐습니다. 다시 로그인하세요.');
    const email = member_(session.email);
    let data;
    switch (request.action) {
      case 'capabilities': data = {partialApproval: 1, assetKeyPolicy: 'localOnly', xlsxSource: 1, instanceFieldPolicy: 'inventoryOnly'}; break;
      case 'snapshot': data = snapshot_(); break;
      case 'list': data = proposals_().map(f => JSON.parse(f.getBlob().getDataAsString())).map(p => {
        delete p.baseline; return p;
      }).sort((a, b) => b.created.localeCompare(a.created)); break;
      case 'get': data = readProposal_(request.id).value; data.units = reviewUnits_(data); break;
      case 'submit': data = submit_(request, email); break;
      case 'approve': data = decide_(request.id, email, true, request.accepted, request.selectionVersion); break;
      case 'reject': data = decide_(request.id, email, false); break;
      case 'logout': props.deleteProperty('session:' + hash_(request.token)); data = {}; break;
      default: throw new Error('지원하지 않는 작업입니다.');
    }
    return json_({ok: true, data: data});
  } catch (err) { return json_({ok: false, error: String(err.message)}); }
  finally { releaseSource_(); if (locked) lock.releaseLock(); }
}

function source_() { return sourceContext_().book; }
function snapshot_() {
  releaseSource_();
  const book = source_();
  const tabs = {}, fingerprint = {};
  book.getSheets().forEach(sheet => {
    const name = sheet.getName();
    const range = sheet.getDataRange(), values = range.getValues(), formulas = range.getFormulas();
    tabs[name] = values;
    fingerprint[name] = values.map((row, r) => row.map((v, c) => formulas[r][c] || v));
  });
  const source = sourceContext_();
  return {tabs: tabs, revision: source.kind === 'xlsx' ? source.revision : hash_(source.id + ':' + JSON.stringify(fingerprint)),
    source: {id: source.id, format: source.kind, name: source.name, url: 'https://docs.google.com/spreadsheets/d/' + source.id + '/edit'}};
}
function proposals_() {
  const files = DriveApp.getFolderById(config_().getProperty('PROPOSAL_FOLDER_ID')).getFiles();
  const result = [];
  while (files.hasNext()) { const f = files.next(); if (/^[a-f0-9]{32}\.json$/.test(f.getName())) result.push(f); }
  return result;
}
function readProposal_(id) {
  if (!/^[a-f0-9]{32}$/.test(String(id))) throw new Error('요청 ID가 잘못됐습니다.');
  const files = DriveApp.getFolderById(config_().getProperty('PROPOSAL_FOLDER_ID')).getFilesByName(id + '.json');
  if (!files.hasNext()) throw new Error('요청을 찾을 수 없습니다.');
  const file = files.next();
  return {file: file, value: JSON.parse(file.getBlob().getDataAsString())};
}
function localOnlyField_(tab, header) {
  if (header === 'm_assetKey') return true;
  const field = String(header).replace(/^m_/, '').toLowerCase();
  if (String(tab).startsWith('ItemData_')) {
    if (['handle','dataid','slotindex','quantity','size','star','quality','upgradelevel','equipmentstate','state'].includes(field)) return true;
    if (['ItemData_Equipment','ItemData_Equipment_New'].includes(tab)) return ['rarity','main','mainvalue','options'].includes(field);
  }
  return tab === 'BattleFishData' && ['size','star','quality','currenthp'].includes(field);
}
function sheetCells_(change) {
  const cells = Object.assign({}, change.cells);
  Object.keys(cells).filter(field => localOnlyField_(change.tab, field)).forEach(field => delete cells[field]);
  return cells;
}
function submit_(request, email) {
  if (!Array.isArray(request.patch) || !request.patch.length || request.patch.length > 500) throw new Error('변경 데이터가 없거나 너무 많습니다.');
  request.patch = request.patch.map(change => change.cells ? Object.assign({}, change, {cells: sheetCells_(change)}) : change);
  const title = String(request.title || '').trim();
  if (!title || title.length > 200) throw new Error('변경 제목을 1~200자로 작성하세요.');
  const source = snapshot_();
  if (source.revision !== request.revision) throw new Error('원본 시트가 변경됐습니다. 새로 불러와 수정하세요.');
  plan_(source, request.patch); // Server-side validation before submission.
  const id = hash_(email + request.revision + title + JSON.stringify(request.patch)).slice(0, 32);
  const folder = DriveApp.getFolderById(config_().getProperty('PROPOSAL_FOLDER_ID'));
  if (folder.getFilesByName(id + '.json').hasNext()) return readProposal_(id).value;
  const proposal = {id: id, title: title, author: email, status: 'pending',
    created: new Date().toISOString(), revision: request.revision, sourceId: source.source.id, patch: request.patch, baseline: source};
  proposal.units = reviewUnits_(proposal);
  if (!proposal.units.length) throw new Error('시트에 반영할 변경이 없습니다. 리소스 키와 개체 값은 시트에 저장하지 않습니다.');
  folder.createFile(id + '.json', JSON.stringify(proposal), MimeType.PLAIN_TEXT);
  return proposal;
}
function reviewUnits_(proposal) {
  const units = [];
  function equal(before, after) {
    if (typeof before === 'boolean') return String(before) === String(after).toLowerCase();
    if (typeof before === 'number' && after !== '' && after != null) return before === Number(after);
    return String(before == null ? '' : before) === String(after == null ? '' : after);
  }
  (proposal.patch || []).forEach(change => {
    const tab = change.tab, id = Number(change.id), prefix = tab + ':' + id + ':';
    const rows = proposal.baseline.tabs[tab] || [], headers = rows[0] || [], idColumn = headers.indexOf('m_id');
    const before = rows.slice(2).find(row => idColumn >= 0 && Number(row[idColumn]) === id);
    if (change.remove) {
      if (before) units.push({key: prefix + '$delete', tab, id, kind: 'delete', before: before[headers.indexOf('m_name')] || ''});
      return;
    }
    if (Array.isArray(change.steps)) {
      const cell = (row, key) => row[headers.indexOf(key)];
      const steps = rows.slice(2).filter(row => Number(cell(row, 'equipment_id')) === id).map(row => ({equipment_id: id,
        level: Number(cell(row, 'level')), m_goldCost: Number(cell(row, 'm_goldCost')), m_materialCosts: String(cell(row, 'm_materialCosts') || '')})).sort((a,b) => a.level-b.level);
      const after = change.steps.map(row => ({equipment_id: Number(row.equipment_id), level: Number(row.level),
        m_goldCost: Number(row.m_goldCost), m_materialCosts: String(row.m_materialCosts || '')}));
      if (JSON.stringify(steps) !== JSON.stringify(after)) units.push({key: prefix + '$steps', tab, id, kind: 'steps', before: steps, after});
      return;
    }
    const cells = sheetCells_(change);
    if (!before) { units.push({key: prefix + '$create', tab, id, kind: 'create', after: cells}); return; }
    Object.keys(cells).filter(field => field !== 'm_id' && !field.startsWith('#')).forEach(field => {
      const old = before[headers.indexOf(field)];
      if (!equal(old, cells[field])) units.push({key: prefix + encodeURIComponent(field), tab, id, kind: 'field', field,
        before: old == null ? '' : old, after: cells[field]});
    });
  });
  return units;
}

function selectedPatch_(proposal, accepted) {
  const units = reviewUnits_(proposal), allowed = new Set(units.map(unit => unit.key));
  if (!Array.isArray(accepted) || !accepted.length || accepted.some(key => typeof key !== 'string' || !allowed.has(key)) || new Set(accepted).size !== accepted.length)
    throw new Error('승인할 변경을 선택하세요. 알 수 없거나 중복된 선택은 사용할 수 없습니다.');
  const selected = new Set(accepted), result = [];
  proposal.patch.forEach(change => {
    const chosen = units.filter(unit => unit.tab === change.tab && unit.id === Number(change.id) && selected.has(unit.key));
    if (!chosen.length) return;
    if (chosen[0].kind !== 'field') {
      const copy = JSON.parse(JSON.stringify(change)); if (copy.cells) copy.cells = sheetCells_(copy);
      result.push(copy); return;
    }
    const rows = proposal.baseline.tabs[change.tab], headers = rows[0], idColumn = headers.indexOf('m_id');
    const before = rows.slice(2).find(row => Number(row[idColumn]) === Number(change.id));
    const cells = {m_id: change.id, m_name: before[headers.indexOf('m_name')]};
    chosen.forEach(unit => cells[unit.field] = change.cells[unit.field]);
    result.push({tab: change.tab, id: change.id, cells});
  });
  return result;
}

function decide_(id, email, approve, accepted, selectionVersion) {
  const stored = readProposal_(id), p = stored.value;
  const units = reviewUnits_(p), keys = units.map(unit => unit.key);
  if (selectionVersion !== undefined && selectionVersion !== 1) throw new Error('지원하지 않는 부분 승인 규격입니다.');
  if (accepted !== undefined && selectionVersion !== 1) throw new Error('부분 승인 규격을 확인하세요.');
  if (approve && selectionVersion === 1 && !Array.isArray(accepted)) throw new Error('승인할 변경 목록이 필요합니다.');
  const chosen = approve ? (accepted === undefined ? keys : accepted) : [];
  const patch = approve ? selectedPatch_(p, chosen) : [];
  const decisionHash = hash_(JSON.stringify({approve, accepted: chosen.slice().sort()}));
  if (p.status !== 'pending') {
    if (p.decisionHash === decisionHash && ['approved','partially_approved','rejected'].includes(p.status)) { p.units = units; return p; }
    if (!p.decisionHash && accepted === undefined && p.status === (approve ? 'approved' : 'rejected')) { p.units = units; return p; }
    throw new Error('이미 처리됐거나 복구 확인이 필요한 요청입니다.');
  }
  if (approve) {
    if (p.sourceId && p.sourceId !== config_().getProperty('SPREADSHEET_ID')) throw new Error('다른 원본 파일의 요청입니다. 현재 원본에서 다시 요청하세요.');
    const snapshot = snapshot_();
    if (snapshot.revision !== p.revision) throw new Error('요청 후 원본이 변경됐습니다. 재검토·재요청이 필요합니다.');
    let requests;
    try { requests = plan_(snapshot, patch); }
    catch (err) { throw new Error('선택한 변경을 함께 적용할 수 없습니다: ' + err.message); }
    const prepared = prepareSourceWrite_(requests);
    const backupId = backupSource_(prepared, p.id);
    if (backupId) p.backupId = backupId;
    if (prepared.md5) p.expectedChecksum = prepared.md5;
    // Persist intent first. An ambiguous write failure cannot be retried as a fresh approval.
    p.status = 'applying'; p.reviewer = email; p.decisionHash = decisionHash;
    p.accepted = chosen.slice(); p.rejected = keys.filter(key => !chosen.includes(key)); p.appliedPatch = patch;
    stored.file.setContent(JSON.stringify(p));
    try {
      commitSource_(prepared);
    } catch (err) {
      if (err.sourceConflict) {
        p.status = 'pending'; p.error = err.message;
        ['accepted','rejected','appliedPatch','decisionHash','reviewer'].forEach(key => delete p[key]);
        stored.file.setContent(JSON.stringify(p)); throw err;
      }
      p.status = 'needs_check'; p.error = '반영 응답을 확인하지 못했습니다. 담당자가 시트와 요청을 확인해야 합니다.';
      stored.file.setContent(JSON.stringify(p)); throw new Error(p.error);
    }
  }
  p.status = approve ? (chosen.length === keys.length ? 'approved' : 'partially_approved') : 'rejected';
  p.accepted = chosen.slice(); p.rejected = keys.filter(key => !chosen.includes(key)); p.decisionHash = decisionHash;
  p.reviewer = email; p.decided = new Date().toISOString(); p.units = units;
  stored.file.setContent(JSON.stringify(p));
  return p;
}

function plan_(snapshot, patch) {
  const book = source_(), requests = [], touched = new Set(), writes = new Map();
  const tabs = JSON.parse(JSON.stringify(snapshot.tabs));
  function write(tab, r, c, text) {
    const sheet = book.getSheetByName(tab), before = tabs[tab][r][c];
    if (localOnlyField_(tab, tabs[tab][0][c])) text = '';
    if (String(before == null ? '' : before) === String(text == null ? '' : text)) return;
    if (!localOnlyField_(tab, tabs[tab][0][c]) && r < sheet.getMaxRows() && sheet.getRange(r + 1, c + 1).getFormula()) throw new Error(tab + ': 계산 수식 열은 수정할 수 없습니다.');
    let value;
    if (text !== '' && text != null) {
      const header = tabs[tab][0][c];
      const numeric = !['m_name', 'm_description', 'm_assetKey'].includes(header) && (typeof before === 'number' || /^-?(?:\d+\.?\d*|\.\d+)(?:e[+-]?\d+)?$/i.test(String(text)));
      value = typeof before === 'boolean' || /^(true|false)$/i.test(String(text)) ? {boolValue: String(text).toLowerCase() === 'true'}
        : numeric ? {numberValue: Number(text)} : {stringValue: String(text)};
      if (value.numberValue !== undefined && !Number.isFinite(value.numberValue)) throw new Error('유한한 숫자만 입력하세요.');
    }
    tabs[tab][r][c] = text;
    writes.set(tab + ':' + r + ':' + c, {updateCells: {range: {sheetId: sheet.getSheetId(), startRowIndex: r, endRowIndex: r + 1, startColumnIndex: c, endColumnIndex: c + 1},
      rows: [{values: [value ? {userEnteredValue: value} : {}]}], fields: 'userEnteredValue'}});
  }
  function emptyRow(tab, key) {
    const rows = tabs[tab];
    let r = rows.findIndex((row, i) => i >= 2 && String(row[key] || '') === '' &&
      rows[0].every((h, c) => !h || localOnlyField_(tab, h) || String(h).startsWith('#') || String(row[c] || '') === ''));
    if (r < 0) {
      r = rows.length; rows.push(rows[0].map(() => ''));
      const sheet = book.getSheetByName(tab);
      if (r >= sheet.getMaxRows()) requests.push({appendDimension: {sheetId: sheet.getSheetId(), dimension: 'ROWS', length: r - sheet.getMaxRows() + 1}});
    }
    return r;
  }
  patch.forEach(change => {
    const tab = change.tab, rows = tabs[tab], id = Number(change.id), key = tab + ':' + id;
    if (DATA_TABS.indexOf(tab) < 0 || !rows || !Number.isInteger(id) || id <= 0 || touched.has(key)) throw new Error('탭/ID/중복 변경을 확인하세요.');
    touched.add(key);
    const headers = rows[0];
    if (tab === 'EquipmentUpgrades') {
      if (!Array.isArray(change.steps)) throw new Error('강화 단계 형식을 확인하세요.');
      const parent = headers.indexOf('equipment_id'), level = headers.indexOf('level');
      if (parent < 0 || level < 0) throw new Error('강화 시트 헤더가 잘못됐습니다.');
      const old = rows.map((row, r) => r >= 2 && Number(row[parent]) === id ? r : -1).filter(r => r >= 0);
      old.slice(change.steps.length).forEach(r => headers.forEach((h, c) => { if (h && !String(h).startsWith('#')) write(tab, r, c, ''); }));
      change.steps.forEach((step, i) => {
        if (Number(step.equipment_id) !== id || Number(step.level) !== i + 1 || Number(step.m_goldCost) < 0) throw new Error('강화 단계/비용이 잘못됐습니다.');
        const r = old[i] === undefined ? emptyRow(tab, parent) : old[i];
        if (old[i] === undefined && headers.includes('row_key')) write(tab, r, headers.indexOf('row_key'), id + '_' + (i + 1));
        Object.keys(step).forEach(h => { const c = headers.indexOf(h); if (c < 0) throw new Error('없는 열: ' + h); write(tab, r, c, step[h]); });
      });
      return;
    }
    const keyCol = headers.indexOf('m_id');
    if (keyCol < 0) throw new Error('m_id 열이 없습니다: ' + tab);
    const found = rows.map((row, r) => r >= 2 && Number(row[keyCol]) === id ? r : -1).filter(r => r >= 0);
    if (found.length > 1) throw new Error('원본에 중복 ID가 있습니다: ' + key);
    if (change.remove) { if (found.length) headers.forEach((h, c) => { if (h && !String(h).startsWith('#')) write(tab, found[0], c, ''); }); return; }
    const cells = change.cells;
    if (!cells || Number(cells.m_id) !== id || !String(cells.m_name || '').trim()) throw new Error('ID/이름이 잘못됐습니다.');
    const r = found.length ? found[0] : emptyRow(tab, keyCol);
    Object.keys(cells).forEach(h => {
      const c = headers.indexOf(h);
      if (c < 0 || h.startsWith('#')) throw new Error('수정할 수 없는 열: ' + h);
      write(tab, r, c, cells[h]);
    });
    headers.forEach((header, c) => { if (localOnlyField_(tab, header)) write(tab, r, c, ''); });
  });
  validate_(tabs);
  return requests.concat(Array.from(writes.values()));
}

function validate_(tabs) {
  const ids = {};
  Object.keys(tabs).forEach(tab => {
    const rows = tabs[tab], c = rows[0] ? rows[0].indexOf('m_id') : -1;
    if (c >= 0) ids[tab] = new Set(rows.slice(2).map(row => Number(row[c])).filter(n => Number.isInteger(n) && n > 0));
  });
  DATA_TABS.filter(t => t !== 'EquipmentUpgrades' && tabs[t]).forEach(tab => {
    const rows = tabs[tab], h = rows[0], idCol = h.indexOf('m_id');
    ids[tab] = new Set();
    rows.slice(2).forEach(row => {
      if (!row[idCol]) return;
      const id = Number(row[idCol]);
      if (!Number.isInteger(id) || id <= 0 || ids[tab].has(id)) throw new Error(tab + ': 중복/잘못된 ID');
      ids[tab].add(id);
      const cell = name => row[h.indexOf(name)];
      ['m_mainMin', 'm_mainMax', 'm_min', 'm_max', 'm_weight', 'm_basePrice', 'm_price', 'm_tier'].forEach(name => {
        const v = cell(name);
        if (v !== undefined && v !== '' && !Number.isFinite(Number(v))) throw new Error(tab + ': 숫자 형식 오류 ' + name);
      });
      if (Number(cell('m_mainMin')) > Number(cell('m_mainMax')) || Number(cell('m_min')) > Number(cell('m_max'))) throw new Error(tab + ': 최소/최대 범위 오류');
      if (Number(cell('m_weight')) < 0) throw new Error('음수 가중치는 사용할 수 없습니다.');
      if (tab === 'BattleFishData') {
        const min = Number(cell('m_minSize')), max = Number(cell('m_maxSize'));
        const parts = String(cell('m_qualityThresholds') || '').split(';').map(Number);
        if (!(Number(cell('m_maxHp')) > 0) || min > max || parts.length !== 4 ||
            parts.some((v, i) => !Number.isFinite(v) || v < min || v > max || (i > 0 && v <= parts[i - 1])))
          throw new Error('BattleFishData#' + id + ': 체력/크기/성급 경계값을 확인하세요.');
      }
      if (tab === 'EquipmentOptionPool') {
        const stats = ['CriticalChance','MapMovementSpeedPerTime','InventorySize','GoldGettingMultiply','HealthPoint','AttackPoint','FlatAttackPoint','ArmorPenetration','MultiHitChance','CriticalDamage','CCDuration','BiteTime','HookingTiming','SizeModifier','RarityProbability','Str','Tec','Luk'];
        const statIds = [3,8,9,12,13,14,15,16,17,18,19,20,21,22,23,24,25,26];
        if (!stats.includes(String(cell('m_stat'))) && !statIds.includes(Number(cell('m_stat'))))
          throw new Error('알 수 없는 보조스탯입니다.');
        if (!['Add','Multiply','0','1'].includes(String(cell('m_operation')))) throw new Error('알 수 없는 연산입니다.');
        if (!Number.isInteger(Number(cell('m_weight')))) throw new Error('옵션 가중치는 정수여야 합니다.');
        const mounts = ['FishingRod','FishingLine','Reel','Lure','Hat','Uniform','Gloves','Engine','Storage','GPS','Bait','Groundbait'];
        const areas = String(cell('m_mountingAreas') || '').split(',').map(x => x.trim());
        if (!areas.length || areas.some(x => !mounts.includes(x))) throw new Error('옵션 허용 부위를 확인하세요.');
      }

    });
  });
  function requireItem(type, id) {
    const tab = ({Fish:'ItemData_Fish',Materials:'ItemData_Materials',Equipment:'ItemData_Equipment',Consumables:'ItemData_Consumables',RandomDrop:'RandomTableData',ItemData_RandomDrop:'RandomTableData'})[type] || type;
    const canonical = tab === 'ItemData_Equipment_New' ? 'ItemData_Equipment' : tab;
    if (!Number.isInteger(Number(id)) || !ids[canonical] || !ids[canonical].has(Number(id))) throw new Error('없는 참조: ' + type + ':' + id);
  }
  Object.keys(tabs).forEach(tab => {
    const rows = tabs[tab], h = rows[0] || [], key = h.indexOf('m_id');
    if (key < 0) return;
    rows.slice(2).filter(row => row[key]).forEach(row => {
      const cell = name => row[h.indexOf(name)];
      if (tab === 'ShopProducts') {
        const types = ['Fish','Materials','Consumables','Equipment'];
        const type = types[Number(cell('m_itemType'))] || cell('m_itemType');
        if (type === 'Fish' || !(Number(cell('m_price')) > 0)) throw new Error('상점 종류/가격이 잘못됐습니다.');
        requireItem(type, cell('m_baseId'));
      }
      if (cell('m_resultType') && cell('m_resultId')) requireItem(cell('m_resultType'), cell('m_resultId'));
      ['m_drops','m_ingredients'].forEach(name => {
        if (!cell(name)) return;
        String(cell(name)).split(';').filter(Boolean).forEach(text => {
          const parts = text.split(':'); requireItem(parts[0], parts[1]);
          const count = Number(parts[2]), probability = Number(parts[3]);
          if (!Number.isInteger(count) || count <= 0 || name === 'm_drops' && (!Number.isFinite(probability) || probability < 0 || probability > 1))
            throw new Error('수량/확률이 잘못됐습니다: ' + name);
        });
      });
    });
  });
  if (tabs.EquipmentUpgrades) {
    const rows = tabs.EquipmentUpgrades, h = rows[0], parent = h.indexOf('equipment_id'), used = new Set();
    rows.slice(2).filter(row => row[parent]).forEach(row => {
      const id = Number(row[parent]), level = Number(row[h.indexOf('level')]), key = id + ':' + level;
      requireItem('Equipment', id);
      if (!Number.isInteger(level) || level <= 0 || used.has(key) || Number(row[h.indexOf('m_goldCost')]) < 0) throw new Error('강화 단계/비용이 잘못됐습니다.');
      used.add(key);
      String(row[h.indexOf('m_materialCosts')] || '').split(';').filter(Boolean).forEach(text => {
        const parts = text.split(':'); requireItem('Materials', parts[0]);
        if (!Number.isInteger(Number(parts[1])) || Number(parts[1]) <= 0) throw new Error('강화 재료 수량이 잘못됐습니다.');
      });
    });
  }
  DATA_TABS.filter(t => t !== 'EquipmentUpgrades' && tabs[t]).forEach(tab => {
    const rows = tabs[tab], h = rows[0];
    rows.slice(2).filter(row => row[h.indexOf('m_id')]).forEach(row => {
      [['m_itemFish_id', 'ItemData_Fish'], ['m_aquariumMaterial_id', 'ItemData_Materials']].forEach(pair => {
        const c = h.indexOf(pair[0]), id = c < 0 ? 0 : Number(row[c]);
        if (id && (!ids[pair[1]] || !ids[pair[1]].has(id))) throw new Error('없는 참조: ' + pair[0] + ':' + id);
      });
    });
  });
}
