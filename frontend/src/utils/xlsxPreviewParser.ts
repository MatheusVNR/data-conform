/**
 * Leitor leve e determinístico de planilhas Excel OpenXML (.xlsx) no navegador (Zero-Dependency, LGPD Client-Side).
 * Extrai até `maxRows` linhas da primeira aba visível usando DecompressionStream('deflate-raw') e DOMParser nativos,
 * sem transmitir o arquivo ao servidor durante o uso do Simulador Interativo.
 */

interface ZipEntryMeta {
  name: string;
  compressionMethod: number;
  compressedSize: number;
  uncompressedSize: number;
  localHeaderOffset: number;
}

interface CellStyleKind {
  isDate: boolean;
  zeroPadDigits: number;
}

const MAX_ZIP_ENTRIES = 512;
const MAX_ENTRY_UNCOMPRESSED_BYTES = 16 * 1024 * 1024; // 16 MB teto por XML no navegador
const MAX_COLUMNS_PER_ROW = 256;

const BUILT_IN_DATE_NUM_FMT_IDS: ReadonlySet<number> = new Set<number>([
  14, 15, 16, 17, 18, 19, 20, 21, 22,
  27, 28, 29, 30, 31, 32, 33, 34, 35, 36,
  45, 46, 47, 50, 51, 52, 53, 54, 55, 56, 57, 58,
]);

function normalizeZipPath(rawPath: string): string {
  const parts: string[] = rawPath.replace(/\\/g, '/').replace(/^\/+/, '').split('/');
  const stack: string[] = [];
  for (const part of parts) {
    if (!part || part === '.') continue;
    if (part === '..') {
      stack.pop();
    } else {
      stack.push(part);
    }
  }
  return stack.join('/');
}

function parseZipCentralDirectory(buffer: ArrayBuffer): Map<string, ZipEntryMeta> {
  const bytes: Uint8Array = new Uint8Array(buffer);
  const view: DataView = new DataView(buffer);

  if (bytes.length < 22 || view.getUint32(0, true) !== 0x04034b50) {
    throw new Error('O arquivo .xlsx selecionado não é uma planilha Excel OpenXML válida.');
  }

  const minEocdSearch: number = Math.max(0, bytes.length - 65557);
  let eocdOffset = -1;
  for (let pos: number = bytes.length - 22; pos >= minEocdSearch; pos--) {
    if (view.getUint32(pos, true) === 0x06054b50) {
      eocdOffset = pos;
      break;
    }
  }

  if (eocdOffset < 0) {
    throw new Error('Não foi possível ler o índice interno da planilha .xlsx.');
  }

  const totalEntries: number = view.getUint16(eocdOffset + 10, true);
  const cdOffset: number = view.getUint32(eocdOffset + 16, true);

  if (totalEntries === 0 || totalEntries > MAX_ZIP_ENTRIES) {
    throw new Error('Estrutura interna do arquivo .xlsx inválida ou excede o limite de segurança.');
  }

  const decoder: TextDecoder = new TextDecoder('utf-8');
  const entries: Map<string, ZipEntryMeta> = new Map<string, ZipEntryMeta>();
  let ptr: number = cdOffset;

  for (let i = 0; i < totalEntries; i++) {
    if (ptr + 46 > bytes.length || view.getUint32(ptr, true) !== 0x02014b50) {
      throw new Error('Cabeçalho de diretório central corrompido no arquivo .xlsx.');
    }

    const compressionMethod: number = view.getUint16(ptr + 10, true);
    const compressedSize: number = view.getUint32(ptr + 20, true);
    const uncompressedSize: number = view.getUint32(ptr + 24, true);
    const fileNameLen: number = view.getUint16(ptr + 28, true);
    const extraLen: number = view.getUint16(ptr + 30, true);
    const commentLen: number = view.getUint16(ptr + 32, true);
    const localHeaderOffset: number = view.getUint32(ptr + 42, true);

    const rawName: string = decoder.decode(bytes.subarray(ptr + 46, ptr + 46 + fileNameLen));
    const normName: string = normalizeZipPath(rawName);
    entries.set(normName.toLowerCase(), {
      name: normName,
      compressionMethod,
      compressedSize,
      uncompressedSize,
      localHeaderOffset,
    });

    ptr += 46 + fileNameLen + extraLen + commentLen;
  }

  return entries;
}

async function extractZipEntryText(buffer: ArrayBuffer, entry: ZipEntryMeta): Promise<string> {
  if (entry.uncompressedSize > MAX_ENTRY_UNCOMPRESSED_BYTES) {
    throw new Error('A planilha .xlsx excede o tamanho máximo suportado na pré-visualização instantânea.');
  }

  const bytes: Uint8Array = new Uint8Array(buffer);
  const view: DataView = new DataView(buffer);
  const offset: number = entry.localHeaderOffset;

  if (offset + 30 > bytes.length || view.getUint32(offset, true) !== 0x04034b50) {
    throw new Error('Entrada interna corrompida na planilha .xlsx.');
  }

  const localNameLen: number = view.getUint16(offset + 26, true);
  const localExtraLen: number = view.getUint16(offset + 28, true);
  const dataStart: number = offset + 30 + localNameLen + localExtraLen;
  const dataEnd: number = dataStart + entry.compressedSize;

  if (dataEnd > bytes.length) {
    throw new Error('Dados truncados dentro do arquivo .xlsx.');
  }

  const compressedSlice: Uint8Array = bytes.subarray(dataStart, dataEnd);
  const decoder: TextDecoder = new TextDecoder('utf-8');

  if (entry.compressionMethod === 0) {
    return decoder.decode(compressedSlice);
  }

  if (entry.compressionMethod !== 8) {
    throw new Error('Método de compressão não suportado na planilha .xlsx.');
  }

  if (typeof DecompressionStream === 'undefined') {
    throw new Error('Seu navegador não suporta leitura direta de .xlsx no simulador. Crie sua conta gratuita para validar no servidor ou salve como .csv.');
  }

  const copyBuffer: Uint8Array<ArrayBuffer> = new Uint8Array(compressedSlice.byteLength);
  copyBuffer.set(compressedSlice);
  const sourceStream: ReadableStream<Uint8Array<ArrayBuffer>> = new ReadableStream<Uint8Array<ArrayBuffer>>({
    start(controller) {
      controller.enqueue(copyBuffer);
      controller.close();
    },
  });
  const decompressedStream: ReadableStream<Uint8Array> = sourceStream.pipeThrough(
    new DecompressionStream('deflate-raw')
  );

  const reader: ReadableStreamDefaultReader<Uint8Array> = decompressedStream.getReader();
  const chunks: Uint8Array[] = [];
  let totalRead = 0;

  while (true) {
    const step: ReadableStreamReadResult<Uint8Array> = await reader.read();
    if (step.done) break;
    if (step.value) {
      totalRead += step.value.byteLength;
      if (totalRead > MAX_ENTRY_UNCOMPRESSED_BYTES) {
        await reader.cancel();
        throw new Error('A planilha .xlsx descompactada excede o limite de memória do simulador.');
      }
      chunks.push(step.value);
    }
  }

  const merged: Uint8Array = new Uint8Array(totalRead);
  let writeOffset = 0;
  for (const chunk of chunks) {
    merged.set(chunk, writeOffset);
    writeOffset += chunk.byteLength;
  }

  return decoder.decode(merged);
}

function parseXmlDocument(xmlText: string): Document {
  const parser: DOMParser = new DOMParser();
  const doc: Document = parser.parseFromString(xmlText, 'application/xml');
  if (doc.getElementsByTagName('parsererror').length > 0) {
    throw new Error('XML interno inválido na planilha .xlsx.');
  }
  return doc;
}

function getElementsByLocalName(parent: Document | Element, localName: string): Element[] {
  const wildcard: HTMLCollectionOf<Element> = parent.getElementsByTagName('*');
  const matched: Element[] = [];
  for (let i = 0; i < wildcard.length; i++) {
    const el: Element = wildcard[i];
    if (el.localName === localName) {
      matched.push(el);
    }
  }
  return matched;
}

async function resolveFirstVisibleSheetPath(
  buffer: ArrayBuffer,
  entries: Map<string, ZipEntryMeta>
): Promise<string> {
  const wbEntry: ZipEntryMeta | undefined = entries.get('xl/workbook.xml');
  const relsEntry: ZipEntryMeta | undefined = entries.get('xl/_rels/workbook.xml.rels');

  if (wbEntry && relsEntry) {
    const relsDoc: Document = parseXmlDocument(await extractZipEntryText(buffer, relsEntry));
    const relMap: Map<string, string> = new Map<string, string>();
    for (const relEl of getElementsByLocalName(relsDoc, 'Relationship')) {
      const id: string | null = relEl.getAttribute('Id');
      const target: string | null = relEl.getAttribute('Target');
      if (id && target) {
        const resolved: string = target.startsWith('/')
          ? normalizeZipPath(target)
          : normalizeZipPath(`xl/${target}`);
        relMap.set(id, resolved.toLowerCase());
      }
    }

    const wbDoc: Document = parseXmlDocument(await extractZipEntryText(buffer, wbEntry));
    let firstAnyRelId: string | null = null;
    let firstVisibleRelId: string | null = null;

    for (const sheetEl of getElementsByLocalName(wbDoc, 'sheet')) {
      const state: string = (sheetEl.getAttribute('state') ?? '').toLowerCase();
      const rId: string | null =
        sheetEl.getAttribute('r:id') ??
        sheetEl.getAttributeNS('http://schemas.openxmlformats.org/officeDocument/2006/relationships', 'id');

      if (rId) {
        if (!firstAnyRelId) firstAnyRelId = rId;
        if (state !== 'hidden' && state !== 'veryhidden') {
          firstVisibleRelId = rId;
          break;
        }
      }
    }

    const chosenRel: string | null = firstVisibleRelId ?? firstAnyRelId;
    if (chosenRel) {
      const mappedPath: string | undefined = relMap.get(chosenRel);
      if (mappedPath && entries.has(mappedPath)) {
        return mappedPath;
      }
    }
  }

  if (entries.has('xl/worksheets/sheet1.xml')) {
    return 'xl/worksheets/sheet1.xml';
  }

  for (const key of entries.keys()) {
    if (key.startsWith('xl/worksheets/') && key.endsWith('.xml')) {
      return key;
    }
  }

  throw new Error('Nenhuma aba de dados foi encontrada dentro do arquivo .xlsx.');
}

async function loadSharedStrings(
  buffer: ArrayBuffer,
  entries: Map<string, ZipEntryMeta>
): Promise<string[]> {
  const sstEntry: ZipEntryMeta | undefined = entries.get('xl/sharedStrings.xml'.toLowerCase());
  if (!sstEntry) return [];

  const doc: Document = parseXmlDocument(await extractZipEntryText(buffer, sstEntry));
  const result: string[] = [];
  for (const siEl of getElementsByLocalName(doc, 'si')) {
    const tNodes: Element[] = getElementsByLocalName(siEl, 't');
    let combined = '';
    for (const tNode of tNodes) {
      combined += tNode.textContent ?? '';
    }
    result.push(combined);
  }
  return result;
}

function classifyFormat(numFmtId: number, customFmts: Map<number, string>): CellStyleKind {
  if (BUILT_IN_DATE_NUM_FMT_IDS.has(numFmtId)) {
    return { isDate: true, zeroPadDigits: 0 };
  }

  const rawCode: string | undefined = customFmts.get(numFmtId);
  if (!rawCode) {
    return { isDate: false, zeroPadDigits: 0 };
  }

  const firstSection: string = rawCode.split(';')[0] ?? '';
  const stripped: string = firstSection.replace(/"[^"]*"|\[[^\]]*\]|\\./g, '');

  const hasDateToken: boolean = /[yYdD]/.test(stripped);
  const hasNumPlaceholder: boolean = /[0#]/.test(stripped);
  if (hasDateToken && !hasNumPlaceholder) {
    return { isDate: true, zeroPadDigits: 0 };
  }

  const isBrDocMask: boolean = stripped.includes('-') || stripped.includes('/');
  const hasDecimalDot: boolean = stripped.includes('.') && !isBrDocMask;
  if (!hasDecimalDot && !stripped.includes('#') && !stripped.includes('%') && /^[0.\-/ ]+$/.test(stripped)) {
    const zeroMatches: RegExpMatchArray | null = stripped.match(/0/g);
    const zeroCount: number = zeroMatches ? zeroMatches.length : 0;
    if (zeroCount >= 8 && zeroCount <= 14) {
      return { isDate: false, zeroPadDigits: zeroCount };
    }
  }

  return { isDate: false, zeroPadDigits: 0 };
}

async function loadCellStyles(
  buffer: ArrayBuffer,
  entries: Map<string, ZipEntryMeta>
): Promise<CellStyleKind[]> {
  const stylesEntry: ZipEntryMeta | undefined = entries.get('xl/styles.xml');
  if (!stylesEntry) return [];

  const doc: Document = parseXmlDocument(await extractZipEntryText(buffer, stylesEntry));
  const customFmts: Map<number, string> = new Map<number, string>();

  for (const fmtEl of getElementsByLocalName(doc, 'numFmt')) {
    const idNum: number = Number(fmtEl.getAttribute('numFmtId') ?? '');
    const code: string | null = fmtEl.getAttribute('formatCode');
    if (Number.isFinite(idNum) && code) {
      customFmts.set(idNum, code);
    }
  }

  const cellXfsList: Element[] = getElementsByLocalName(doc, 'cellXfs');
  if (cellXfsList.length === 0) return [];

  const styles: CellStyleKind[] = [];
  const children: HTMLCollection = cellXfsList[0].children;
  for (let i = 0; i < children.length; i++) {
    const xfEl: Element = children[i];
    if (xfEl.localName === 'xf') {
      const fmtId: number = Number(xfEl.getAttribute('numFmtId') ?? '0');
      styles.push(classifyFormat(Number.isFinite(fmtId) ? fmtId : 0, customFmts));
    }
  }
  return styles;
}

function parseColIndex(cellRef: string | null, fallback: number): number {
  if (!cellRef) return fallback;
  let col = 0;
  let count = 0;
  for (let i = 0; i < cellRef.length; i++) {
    const code: number = cellRef.charCodeAt(i);
    if (code >= 65 && code <= 90) {
      col = col * 26 + (code - 64);
      count++;
    } else if (code >= 97 && code <= 122) {
      col = col * 26 + (code - 96);
      count++;
    } else {
      break;
    }
  }
  return count > 0 ? col - 1 : fallback;
}

function convertExcelSerialToIsoDate(serial: number): string {
  const adjustedDays: number = serial >= 60 ? Math.floor(serial) - 2 : Math.floor(serial) - 1;
  const utcMs: number = Date.UTC(1900, 0, 1) + adjustedDays * 86_400_000;
  const dt: Date = new Date(utcMs);
  const y: string = String(dt.getUTCFullYear()).padStart(4, '0');
  const m: string = String(dt.getUTCMonth() + 1).padStart(2, '0');
  const d: string = String(dt.getUTCDate()).padStart(2, '0');
  return `${y}-${m}-${d}`;
}

function sanitizeSingleLine(val: string): string {
  return val.replace(/\r\n|\r|\n/g, ' ').trim();
}

function formatCsvCell(val: string): string {
  if (val.includes(';') || val.includes('"')) {
    return `"${val.replace(/"/g, '""')}"`;
  }
  return val;
}

export async function parseXlsxToCsvLines(
  buffer: ArrayBuffer,
  maxDataRows: number = 105
): Promise<string[]> {
  const entries: Map<string, ZipEntryMeta> = parseZipCentralDirectory(buffer);
  const sheetPath: string = await resolveFirstVisibleSheetPath(buffer, entries);
  const sheetEntry: ZipEntryMeta | undefined = entries.get(sheetPath);
  if (!sheetEntry) {
    throw new Error('Aba principal não encontrada na planilha .xlsx.');
  }

  const [sharedStrings, cellStyles, sheetXml] = await Promise.all([
    loadSharedStrings(buffer, entries),
    loadCellStyles(buffer, entries),
    extractZipEntryText(buffer, sheetEntry),
  ]);

  const doc: Document = parseXmlDocument(sheetXml);
  const rowElements: Element[] = getElementsByLocalName(doc, 'row');
  const csvLines: string[] = [];
  let headerColCount = 0;

  for (const rowEl of rowElements) {
    if (csvLines.length >= maxDataRows + 2) {
      break;
    }

    const rowCells: string[] = [];
    let nextCol = 0;
    const cellNodes: HTMLCollection = rowEl.children;

    for (let cIdx = 0; cIdx < cellNodes.length; cIdx++) {
      const cEl: Element = cellNodes[cIdx];
      if (cEl.localName !== 'c') continue;

      const colIndex: number = parseColIndex(cEl.getAttribute('r'), nextCol);
      if (colIndex >= MAX_COLUMNS_PER_ROW) continue;

      while (rowCells.length < colIndex) {
        rowCells.push('');
      }

      const cellType: string = cEl.getAttribute('t') ?? '';
      const styleIdx: number = Number(cEl.getAttribute('s') ?? '-1');
      let vText = '';
      let inlineText = '';

      for (let k = 0; k < cEl.children.length; k++) {
        const child: Element = cEl.children[k];
        if (child.localName === 'v') {
          vText = child.textContent ?? '';
        } else if (child.localName === 'is') {
          for (const tNode of getElementsByLocalName(child, 't')) {
            inlineText += tNode.textContent ?? '';
          }
        }
      }

      let formatted = '';
      if (cellType === 'inlineStr') {
        formatted = sanitizeSingleLine(inlineText);
      } else if (cellType === 's') {
        const sstIdx: number = Number(vText);
        formatted =
          Number.isInteger(sstIdx) && sstIdx >= 0 && sstIdx < sharedStrings.length
            ? sanitizeSingleLine(sharedStrings[sstIdx])
            : '';
      } else if (cellType === 'str' || cellType === 'e') {
        formatted = sanitizeSingleLine(vText);
      } else if (cellType === 'b') {
        formatted = vText === '1' ? 'TRUE' : vText === '0' ? 'FALSE' : sanitizeSingleLine(vText);
      } else if (vText.trim() !== '') {
        const style: CellStyleKind | undefined =
          styleIdx >= 0 && styleIdx < cellStyles.length ? cellStyles[styleIdx] : undefined;
        const numVal: number = Number(vText);

        if (style?.isDate && Number.isFinite(numVal) && numVal >= 1 && numVal < 2958466) {
          formatted = convertExcelSerialToIsoDate(numVal);
        } else if (Number.isFinite(numVal)) {
          if (Number.isInteger(numVal)) {
            const plainInt: string = numVal.toFixed(0);
            formatted =
              style && style.zeroPadDigits > 0 && numVal >= 0
                ? plainInt.padStart(style.zeroPadDigits, '0')
                : plainInt;
          } else {
            formatted = String(numVal);
          }
        } else {
          formatted = sanitizeSingleLine(vText);
        }
      }

      rowCells[colIndex] = formatted;
      nextCol = colIndex + 1;
    }

    const hasContent: boolean = rowCells.some((cell: string) => cell.trim() !== '');
    if (!hasContent) continue;

    if (headerColCount === 0) {
      while (rowCells.length > 0 && rowCells[rowCells.length - 1].trim() === '') {
        rowCells.pop();
      }
      headerColCount = rowCells.length;
    } else {
      while (rowCells.length > headerColCount && rowCells[rowCells.length - 1].trim() === '') {
        rowCells.pop();
      }
      while (rowCells.length < headerColCount) {
        rowCells.push('');
      }
    }

    csvLines.push(rowCells.map(formatCsvCell).join(';'));
  }

  return csvLines;
}
