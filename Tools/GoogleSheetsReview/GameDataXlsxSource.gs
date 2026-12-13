/* Keep the user's XLSX file ID. The native workbook is private calculation scratch space only. */
const XLSX_MIME_ = 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet';
const SHEETS_MIME_ = 'application/vnd.google-apps.spreadsheet';
let gameDataSourceContext_ = null;

function sourceContext_() {
  const id = config_().getProperty('SPREADSHEET_ID');
  if (gameDataSourceContext_ && gameDataSourceContext_.id === id) return gameDataSourceContext_;
  const file = DriveApp.getFileById(id), mime = file.getMimeType();
  if (mime === SHEETS_MIME_) {
    return gameDataSourceContext_ = {id, kind: 'googleSheets', name: file.getName(), book: SpreadsheetApp.openById(id)};
  }
  if (mime !== XLSX_MIME_) throw new Error('원본은 Google 스프레드시트 또는 XLSX여야 합니다.');
  return gameDataSourceContext_ = openXlsxContext_(file);
}

function releaseSource_() {
  const source = gameDataSourceContext_; gameDataSourceContext_ = null;
  if (source && source.scratchId) {
    try { DriveApp.getFileById(source.scratchId).setTrashed(true); }
    catch (err) { console.warn('GameData 임시 계산 파일 정리 필요: ' + source.scratchId); }
  }
}

function digestBytes_(algorithm, bytes) {
  return Utilities.computeDigest(algorithm, bytes).map(b => ('0' + (b & 255).toString(16)).slice(-2)).join('');
}

function driveResponse_(url, options) {
  const settings = Object.assign({muteHttpExceptions: true, followRedirects: false}, options);
  settings.headers = Object.assign({}, settings.headers, {Authorization: 'Bearer ' + ScriptApp.getOAuthToken()});
  return UrlFetchApp.fetch(url, settings);
}

function driveMetadata_(id) {
  const response = driveResponse_('https://www.googleapis.com/drive/v2/files/' + encodeURIComponent(id) +
    '?supportsAllDrives=true&fields=id,title,mimeType,etag,md5Checksum,fileSize,editable', {method: 'get'});
  if (response.getResponseCode() !== 200) throw new Error('원본 파일 정보를 읽지 못했습니다. Google 권한과 파일 ID를 확인하세요.');
  const meta = JSON.parse(response.getContentText());
  if (meta.id !== id || meta.mimeType !== XLSX_MIME_ || !meta.md5Checksum) throw new Error('XLSX 원본 정보를 확인할 수 없습니다.');
  // Never substitute a client hash, wildcard, or weak validator for the provider's version validator.
  if (typeof meta.etag !== 'string' || !/^"[^"\r\n]+"$/.test(meta.etag))
    throw new Error('원본 버전을 조건부 저장할 수 없습니다. 파일은 변경하지 않았습니다.');
  return meta;
}

function openXlsxContext_(file) {
  const id = file.getId(), meta = driveMetadata_(id);
  const blob = file.getBlob().setName(file.getName()), bytes = blob.getBytes();
  if (bytes.length > 10000000) throw new Error('XLSX 원본은 10MB 이하만 지원합니다.');
  const md5 = digestBytes_(Utilities.DigestAlgorithm.MD5, bytes);
  if (md5 !== meta.md5Checksum || driveMetadata_(id).etag !== meta.etag)
    throw new Error('읽는 중 원본이 변경됐습니다. 다시 불러오세요.');
  let scratchId;
  try {
    const scratch = Drive.Files.create({name: '.GameData-calc-' + Utilities.getUuid(), mimeType: SHEETS_MIME_,
      parents: [config_().getProperty('PROPOSAL_FOLDER_ID')]}, blob, {fields: 'id'});
    scratchId = scratch.id;
    if (!scratchId || scratchId === id) throw new Error('임시 계산 파일을 만들지 못했습니다.');
    const book = SpreadsheetApp.openById(scratchId);
    return {id, kind: 'xlsx', name: file.getName(), blob, md5, etag: meta.etag, scratchId, book,
      revision: hash_(id + ':' + digestBytes_(Utilities.DigestAlgorithm.SHA_256, bytes))};
  } catch (err) {
    if (scratchId && scratchId !== id) {
      try { DriveApp.getFileById(scratchId).setTrashed(true); } catch (cleanup) { console.warn('GameData 임시 계산 파일 정리 필요: ' + scratchId); }
    }
    throw err;
  }
}

function prepareSourceWrite_(requests) {
  const source = sourceContext_();
  if (source.kind !== 'xlsx') return {source, requests};
  if (!requests.length) return {source, requests};
  if (config_().getProperty('XLSX_CONDITIONAL_WRITE_VERIFIED') !== 'v2-media-if-match-1')
    throw new Error('XLSX 조건부 저장 검증이 완료되지 않았습니다. 원본은 변경하지 않았습니다.');
  Sheets.Spreadsheets.batchUpdate({requests}, source.scratchId);
  SpreadsheetApp.flush();
  const blob = patchXlsx_(source.blob, source.book, requests);
  const md5 = digestBytes_(Utilities.DigestAlgorithm.MD5, blob.getBytes());
  const current = driveMetadata_(source.id);
  if (current.etag !== source.etag || current.md5Checksum !== source.md5)
    throw new Error('저장 준비 중 원본이 변경됐습니다. 새 원본으로 다시 요청하세요.');
  return {source, requests, blob, md5};
}

function backupSource_(prepared, proposalId) {
  if (prepared.source.kind !== 'xlsx' || !prepared.blob) return null;
  return DriveApp.getFolderById(config_().getProperty('PROPOSAL_FOLDER_ID'))
    .createFile(prepared.source.blob.copyBlob().setName(proposalId + '-before.xlsx')).getId();
}

function commitSource_(prepared) {
  const source = prepared.source;
  if (source.kind !== 'xlsx') {
    if (prepared.requests.length) Sheets.Spreadsheets.batchUpdate({requests: prepared.requests}, source.id);
    return;
  }
  if (!prepared.blob) return;
  // Drive v2 provides the file ETag. This route must pass the deployment probe before being enabled.
  if (config_().getProperty('XLSX_CONDITIONAL_WRITE_VERIFIED') !== 'v2-media-if-match-1')
    throw new Error('XLSX 조건부 저장 검증이 완료되지 않았습니다. 원본은 변경하지 않았습니다.');
  const response = driveResponse_('https://www.googleapis.com/upload/drive/v2/files/' + encodeURIComponent(source.id) +
    '?uploadType=media&supportsAllDrives=true&fields=id,mimeType,etag,md5Checksum', {
      method: 'put', contentType: XLSX_MIME_, payload: prepared.blob.getBytes(), headers: {'If-Match': source.etag}});
  const code = response.getResponseCode();
  if (code === 412) {
    const error = new Error('원본이 다른 곳에서 수정되어 저장을 취소했습니다. 다시 불러와 요청하세요.');
    error.sourceConflict = true; throw error;
  }
  if (code < 200 || code >= 300) throw new Error('XLSX 저장 응답을 확인하지 못했습니다. 원본과 백업을 확인하세요.');
  const saved = JSON.parse(response.getContentText());
  if (saved.id !== source.id || saved.mimeType !== XLSX_MIME_ || saved.md5Checksum !== prepared.md5)
    throw new Error('XLSX 저장 결과가 예상과 다릅니다. 자동 재시도하지 말고 원본과 백업을 확인하세요.');
  const current = driveMetadata_(source.id);
  if (current.md5Checksum !== prepared.md5) throw new Error('저장 후 원본이 변경됐습니다. 원본과 백업을 확인하세요.');
}

function patchXlsx_(blob, book, requests) {
  const main = XmlService.getNamespace('http://schemas.openxmlformats.org/spreadsheetml/2006/main');
  const rel = XmlService.getNamespace('http://schemas.openxmlformats.org/officeDocument/2006/relationships');
  const parts = {};
  let total = 0;
  Utilities.unzip(blob.copyBlob().setContentType('application/zip')).forEach(part => {
    const name = part.getName(); total += part.getBytes().length;
    if (parts[name] || name.startsWith('/') || name.split('/').includes('..') || total > 50000000)
      throw new Error('안전하게 처리할 수 없는 XLSX 압축 구조입니다.');
    parts[name] = part;
  });
  function text(path) {
    if (!parts[path]) throw new Error('XLSX 구성 요소가 없습니다: ' + path);
    const value = parts[path].getDataAsString('UTF-8');
    if (/<!DOCTYPE|<!\[CDATA\[|<!--/i.test(value)) throw new Error('지원하지 않는 XLSX XML 구조입니다.');
    return value;
  }
  function attribute(element, name, namespace) {
    const a = namespace ? element.getAttribute(name, namespace) : element.getAttribute(name);
    return a ? a.getValue() : '';
  }
  function xmlAttribute(attributes, name) {
    const match = new RegExp('(?:^|\\s)' + name + '\\s*=\\s*(["\'])(.*?)\\1').exec(attributes);
    return match ? match[2] : '';
  }
  function escapeXml(value) {
    return String(value).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&apos;');
  }
  function coordinate(ref) {
    const match = /^([A-Z]+)([1-9]\d*)$/.exec(ref);
    let c = 0;
    if (match) for (const letter of match[1]) c = c * 26 + letter.charCodeAt(0) - 64;
    if (!match || c > 16384 || Number(match[2]) > 1048576) throw new Error('잘못된 XLSX 셀 주소입니다.');
    return {r: Number(match[2]), c};
  }
  function address(r, c) {
    let letters = '';
    while (c > 0) { c--; letters = String.fromCharCode(65 + c % 26) + letters; c = Math.floor(c / 26); }
    return letters + r;
  }
  const cellPattern = /<((?:[A-Za-z_][\w.-]*:)?c)\b((?:[^>"']|"[^"]*"|'[^']*')*?)(?:\/>|>([\s\S]*?)<\/\1\s*>)/g;
  function cellValue(qname, attributes, body, value, formula) {
    const prefix = qname.slice(0, -1), extension = body.search(/<(?:[A-Za-z_][\w.-]*:)?extLst\b/);
    let head = extension < 0 ? body : body.slice(0, extension);
    const tail = extension < 0 ? '' : body.slice(extension);
    head = head.replace(/<((?:[A-Za-z_][\w.-]*:)?(?:v|is))\b[^>]*?(?:\/>|>[\s\S]*?<\/\1\s*>)/g, '');
    if (!formula) head = head.replace(/<((?:[A-Za-z_][\w.-]*:)?f)\b[^>]*?(?:\/>|>[\s\S]*?<\/\1\s*>)/g, '');
    attributes = attributes.replace(/\s+t\s*=\s*(["'])[\s\S]*?\1/g, '');
    let type = '', cached = '';
    if (value !== '' && value != null) {
      if (typeof value === 'number') {
        if (!Number.isFinite(value)) throw new Error('유한하지 않은 XLSX 수치입니다.');
        cached = '<' + prefix + 'v>' + value + '</' + prefix + 'v>';
      } else if (typeof value === 'boolean') {
        type = 'b'; cached = '<' + prefix + 'v>' + (value ? '1' : '0') + '</' + prefix + 'v>';
      } else if (formula) {
        type = /^#(?:N\/A|REF!|VALUE!|DIV\/0!|NAME\?|NUM!|NULL!|ERROR!|SPILL!)/.test(String(value)) ? 'e' : 'str';
        cached = '<' + prefix + 'v>' + escapeXml(value) + '</' + prefix + 'v>';
      } else {
        type = 'inlineStr'; cached = '<' + prefix + 'is><' + prefix + 't xml:space="preserve">' + escapeXml(value) + '</' + prefix + 't></' + prefix + 'is>';
      }
    }
    return '<' + qname + attributes + (type ? ' t="' + type + '"' : '') + '>' + head + cached + tail + '</' + qname + '>';
  }
  const workbook = XmlService.parse(text('xl/workbook.xml'));
  const relationships = XmlService.parse(text('xl/_rels/workbook.xml.rels')).getRootElement();
  const targets = {}, nativeSheets = {}, sheets = {};
  relationships.getChildren().forEach(item => targets[attribute(item, 'Id')] = attribute(item, 'Target'));
  book.getSheets().forEach(sheet => nativeSheets[sheet.getName()] = sheet);
  workbook.getRootElement().getChild('sheets', main).getChildren('sheet', main).forEach(item => {
    const name = attribute(item, 'name'), target = targets[attribute(item, 'id', rel)];
    if (!target || !nativeSheets[name]) throw new Error('XLSX와 계산 사본의 탭 구성이 다릅니다.');
    const path = [];
    (target.startsWith('/') ? target.slice(1) : 'xl/' + target).split('/').forEach(segment => {
      if (segment === '..') path.pop(); else if (segment !== '.') path.push(segment);
    });
    sheets[name] = {name, path: path.join('/'), native: nativeSheets[name], updates: {}};
  });
  if (Object.keys(sheets).length !== book.getSheets().length) throw new Error('계산 사본에 원본과 다른 탭이 있습니다.');
  const byId = {};
  Object.values(sheets).forEach(sheet => byId[sheet.native.getSheetId()] = sheet);
  requests.forEach(request => {
    if (request.appendDimension) return;
    const update = request.updateCells, range = update && update.range, sheet = range && byId[range.sheetId];
    if (!sheet || range.endRowIndex !== range.startRowIndex + 1 || range.endColumnIndex !== range.startColumnIndex + 1 || range.startRowIndex < 2)
      throw new Error('XLSX에는 검증된 데이터 셀 변경만 저장할 수 있습니다.');
    const r = range.startRowIndex + 1, c = range.startColumnIndex + 1;
    if (!Number.isInteger(r) || !Number.isInteger(c) || r > 1048576 || c < 1 || c > 16384) throw new Error('XLSX 셀 범위를 벗어난 변경입니다.');
    const entered = update.rows[0].values[0].userEnteredValue;
    sheet.updates[address(r, c)] = entered ? (entered.numberValue !== undefined ? entered.numberValue : entered.boolValue !== undefined ? entered.boolValue : entered.stringValue) : '';
  });
  // Keep worksheet XML as text. Building DOM trees for hundreds of thousands of styled empty cells exhausts Apps Script memory.
  Object.values(sheets).forEach(sheet => {
    let content = text(sheet.path);
    const keys = Object.keys(sheet.updates), hasFormulas = /<(?:[A-Za-z_][\w.-]*:)?f\b/.test(content);
    if (!keys.length && !hasFormulas) return;
    const values = hasFormulas ? sheet.native.getDataRange().getValues() : [];
    const remaining = new Set(keys);
    content = content.replace(cellPattern, (full, qname, attrs, body = '') => {
      const ref = xmlAttribute(attrs, 'r'), formula = /<(?:[A-Za-z_][\w.-]*:)?f\b/.test(body);
      if (remaining.has(ref)) {
        remaining.delete(ref); return cellValue(qname, attrs, body, sheet.updates[ref], false);
      }
      if (!formula) return full;
      const at = coordinate(ref), value = values[at.r - 1] ? values[at.r - 1][at.c - 1] : '';
      return cellValue(qname, attrs, body, value, true);
    });
    if (remaining.size) {
      const root = /<((?:[A-Za-z_][\w.-]*:)?worksheet)\b/.exec(content);
      if (!root) throw new Error('XLSX 워크시트 선언이 없습니다.');
      const prefix = root[1].slice(0, -'worksheet'.length), pending = {};
      remaining.forEach(ref => {
        const at = coordinate(ref);
        if (!pending[at.r]) pending[at.r] = [];
        pending[at.r].push({ref, c: at.c, xml: cellValue(prefix + 'c', ' r="' + ref + '"', '', sheet.updates[ref], false)});
      });
      const rowNumbers = Object.keys(pending).map(Number).sort((a, b) => a - b);
      let cursor = 0;
      const newRow = r => '<' + prefix + 'row r="' + r + '">' + pending[r].sort((a, b) => a.c - b.c).map(v => v.xml).join('') + '</' + prefix + 'row>';
      let found = false;
      content = content.replace(/<((?:[A-Za-z_][\w.-]*:)?sheetData)\b([^>]*?)(?:\/>|>([\s\S]*?)<\/\1\s*>)/, (full, qname, attrs, body = '') => {
        found = true;
        body = body.replace(/<((?:[A-Za-z_][\w.-]*:)?row)\b([^>]*?)(?:\/>|>([\s\S]*?)<\/\1\s*>)/g, (row, tag, attributes, cells = '') => {
          const r = Number(xmlAttribute(attributes, 'r'));
          let before = '';
          while (cursor < rowNumbers.length && rowNumbers[cursor] < r) before += newRow(rowNumbers[cursor++]);
          if (cursor >= rowNumbers.length || rowNumbers[cursor] !== r) return before + row;
          cursor++;
          pending[r].sort((a, b) => a.c - b.c).forEach(value => {
            let insert = cells.search(/<(?:[A-Za-z_][\w.-]*:)?extLst\b/);
            if (insert < 0) insert = cells.length;
            const regex = new RegExp(cellPattern.source, 'g');
            let match;
            while ((match = regex.exec(cells))) if (coordinate(xmlAttribute(match[2], 'r')).c > value.c) { insert = match.index; break; }
            cells = cells.slice(0, insert) + value.xml + cells.slice(insert);
          });
          return before + '<' + tag + attributes + '>' + cells + '</' + tag + '>';
        });
        while (cursor < rowNumbers.length) body += newRow(rowNumbers[cursor++]);
        return '<' + qname + attrs + '>' + body + '</' + qname + '>';
      });
      if (!found) throw new Error('XLSX 셀 영역이 없습니다.');
    }
    if (keys.length) content = content.replace(/<((?:[A-Za-z_][\w.-]*:)?dimension)\b([^>]*?)\/>/, (full, tag, attrs) => {
      const bounds = xmlAttribute(attrs, 'ref').split(':'), first = bounds[0], last = coordinate(bounds[bounds.length - 1]);
      let r = last.r, c = last.c;
      keys.forEach(ref => { const at = coordinate(ref); r = Math.max(r, at.r); c = Math.max(c, at.c); });
      const ref = first + ':' + address(r, c);
      return '<' + tag + attrs.replace(/\bref\s*=\s*(["']).*?\1/, 'ref="' + ref + '"') + '/>';
    });
    parts[sheet.path] = Utilities.newBlob(content, 'application/xml', sheet.path);
  });
  let calculation = workbook.getRootElement().getChild('calcPr', main);
  if (!calculation) { calculation = XmlService.createElement('calcPr', main); workbook.getRootElement().addContent(calculation); }
  calculation.setAttribute('fullCalcOnLoad', '1').setAttribute('forceFullCalc', '1');
  parts['xl/workbook.xml'] = Utilities.newBlob(XmlService.getRawFormat().setEncoding('UTF-8').format(workbook), 'application/xml', 'xl/workbook.xml');
  return Utilities.zip(Object.values(parts), blob.getName()).setContentType(XLSX_MIME_);
}
