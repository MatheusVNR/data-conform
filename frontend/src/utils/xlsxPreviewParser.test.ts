import { deflateRawSync } from 'node:zlib';
import { describe, expect, it } from 'vitest';
import { parseXlsxToCsvLines } from './xlsxPreviewParser';

function buildTestZip(files: Array<{ name: string; content: string; compress?: boolean }>): ArrayBuffer {
  const encoder: TextEncoder = new TextEncoder();
  const localParts: Uint8Array[] = [];
  const cdParts: Uint8Array[] = [];
  let currentOffset = 0;

  for (const file of files) {
    const nameBytes: Uint8Array = encoder.encode(file.name);
    const rawBytes: Uint8Array = encoder.encode(file.content);
    const useDeflate: boolean = file.compress ?? true;
    const payload: Uint8Array = useDeflate
      ? new Uint8Array(deflateRawSync(rawBytes))
      : rawBytes;
    const method: number = useDeflate ? 8 : 0;

    const localHeader: Uint8Array = new Uint8Array(30 + nameBytes.length + payload.length);
    const lv: DataView = new DataView(localHeader.buffer);
    lv.setUint32(0, 0x04034b50, true);
    lv.setUint16(4, 20, true);
    lv.setUint16(8, method, true);
    lv.setUint32(18, payload.length, true);
    lv.setUint32(22, rawBytes.length, true);
    lv.setUint16(26, nameBytes.length, true);
    localHeader.set(nameBytes, 30);
    localHeader.set(payload, 30 + nameBytes.length);
    localParts.push(localHeader);

    const cdHeader: Uint8Array = new Uint8Array(46 + nameBytes.length);
    const cv: DataView = new DataView(cdHeader.buffer);
    cv.setUint32(0, 0x02014b50, true);
    cv.setUint16(4, 20, true);
    cv.setUint16(6, 20, true);
    cv.setUint16(10, method, true);
    cv.setUint32(20, payload.length, true);
    cv.setUint32(24, rawBytes.length, true);
    cv.setUint16(28, nameBytes.length, true);
    cv.setUint32(42, currentOffset, true);
    cdHeader.set(nameBytes, 46);
    cdParts.push(cdHeader);

    currentOffset += localHeader.length;
  }

  let cdSize = 0;
  for (const part of cdParts) cdSize += part.length;

  const eocd: Uint8Array = new Uint8Array(22);
  const ev: DataView = new DataView(eocd.buffer);
  ev.setUint32(0, 0x06054b50, true);
  ev.setUint16(8, files.length, true);
  ev.setUint16(10, files.length, true);
  ev.setUint32(12, cdSize, true);
  ev.setUint32(16, currentOffset, true);

  const totalLen: number = currentOffset + cdSize + eocd.length;
  const out: Uint8Array = new Uint8Array(totalLen);
  let pos = 0;
  for (const p of localParts) {
    out.set(p, pos);
    pos += p.length;
  }
  for (const p of cdParts) {
    out.set(p, pos);
    pos += p.length;
  }
  out.set(eocd, pos);

  return out.buffer;
}

describe('xlsxPreviewParser', () => {
  it('descompacta .xlsx OpenXML (deflate-raw), preserva zeros à esquerda por máscara, converte datas seriais e preenche colunas vazias', async () => {
    const buffer: ArrayBuffer = buildTestZip([
      {
        name: 'xl/workbook.xml',
        content:
          '<?xml version="1.0" encoding="UTF-8"?>' +
          '<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" ' +
          'xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">' +
          '<sheets>' +
          '<sheet name="Oculta" sheetId="1" state="hidden" r:id="rId1"/>' +
          '<sheet name="Ativa" sheetId="2" r:id="rId2"/>' +
          '</sheets></workbook>',
      },
      {
        name: 'xl/_rels/workbook.xml.rels',
        content:
          '<?xml version="1.0" encoding="UTF-8"?>' +
          '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">' +
          '<Relationship Id="rId1" Type="worksheet" Target="worksheets/sheet1.xml"/>' +
          '<Relationship Id="rId2" Type="worksheet" Target="worksheets/sheet2.xml"/>' +
          '</Relationships>',
      },
      {
        name: 'xl/worksheets/sheet1.xml',
        content:
          '<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="A1" t="inlineStr"><is><t>OCULTA</t></is></c></row></sheetData></worksheet>',
      },
      {
        name: 'xl/styles.xml',
        content:
          '<?xml version="1.0" encoding="UTF-8"?>' +
          '<styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">' +
          '<numFmts count="1"><numFmt numFmtId="165" formatCode="00000000000000"/></numFmts>' +
          '<cellXfs count="3">' +
          '<xf numFmtId="0"/>' +
          '<xf numFmtId="165"/>' +
          '<xf numFmtId="14"/>' +
          '</cellXfs></styleSheet>',
      },
      {
        name: 'xl/sharedStrings.xml',
        content:
          '<?xml version="1.0" encoding="UTF-8"?>' +
          '<sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">' +
          '<si><t>codigo_cliente</t></si>' +
          '<si><t>cnpj_cpf</t></si>' +
          '<si><t>email</t></si>' +
          '<si><t>data_vencimento</t></si>' +
          '<si><t>contato@nuor.exemplo.com.br</t></si>' +
          '</sst>',
      },
      {
        name: 'xl/worksheets/sheet2.xml',
        content:
          '<?xml version="1.0" encoding="UTF-8"?>' +
          '<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>' +
          '<row r="1">' +
          '<c r="A1" t="s"><v>0</v></c>' +
          '<c r="B1" t="s"><v>1</v></c>' +
          '<c r="C1" t="s"><v>2</v></c>' +
          '<c r="D1" t="s"><v>3</v></c>' +
          '</row>' +
          '<row r="2">' +
          '<c r="A2" t="inlineStr"><is><t>C01</t></is></c>' +
          '<c r="B2" s="1"><v>6990590000123</v></c>' +
          '<c r="C2" t="s"><v>4</v></c>' +
          '<c r="D2" s="2"><v>46387</v></c>' +
          '</row>' +
          '<row r="3">' +
          '<c r="A3" t="inlineStr"><is><t>C02</t></is></c>' +
          '<c r="B3" s="0"><v>6990590000123</v></c>' +
          '<c r="D3" s="2"><v>46387</v></c>' +
          '</row>' +
          '</sheetData></worksheet>',
      },
    ]);

    const lines: string[] = await parseXlsxToCsvLines(buffer, 50);
    expect(lines).toEqual([
      'codigo_cliente;cnpj_cpf;email;data_vencimento',
      'C01;06990590000123;contato@nuor.exemplo.com.br;2026-12-31',
      'C02;6990590000123;;2026-12-31',
    ]);
  });

  it('rejeita buffer que não é um arquivo ZIP/OpenXML válido', async () => {
    const invalid: Uint8Array = new TextEncoder().encode('A1_COD;A1_NOME');
    await expect(parseXlsxToCsvLines(invalid.buffer)).rejects.toThrow(/OpenXML/i);
  });
});
