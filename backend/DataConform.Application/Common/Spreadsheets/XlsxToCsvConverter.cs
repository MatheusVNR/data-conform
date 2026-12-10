using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace DataConform.Application.Common.Spreadsheets;

/// <summary>
/// Conversor determinístico e seguro de planilhas Excel OpenXML (.xlsx) para CSV UTF-8 (RFC 4180),
/// sem dependências externas, com proteção contra XXE e Zip Bomb.
/// </summary>
public static class XlsxToCsvConverter
{
    private const int MaxZipEntries = 512;
    private const long MaxMetadataEntryBytes = 32L * 1024L * 1024L;   // 32 MB para sharedStrings/styles
    private const long MaxWorksheetEntryBytes = 128L * 1024L * 1024L; // 128 MB descompactados para sheet XML
    private const int MaxSharedStringsCount = 500_000;
    private const int MaxColumnsPerRow = 512;

    private static readonly HashSet<int> BuiltInDateNumFmtIds = new HashSet<int>
    {
        14, 15, 16, 17, 18, 19, 20, 21, 22,
        27, 28, 29, 30, 31, 32, 33, 34, 35, 36,
        45, 46, 47, 50, 51, 52, 53, 54, 55, 56, 57, 58
    };

    private static readonly Regex QuotedOrBracketRegex = new Regex(
        "\"[^\"]*\"|\\[[^\\]]*\\]|\\\\.",
        RegexOptions.Compiled);

    public static bool HasZipSignature(byte[] buffer, int length)
    {
        return length >= 4 &&
               buffer[0] == 0x50 &&
               buffer[1] == 0x4B &&
               buffer[2] == 0x03 &&
               buffer[3] == 0x04;
    }

    public static async Task ConvertFirstSheetToCsvAsync(
        Stream xlsxStream,
        Stream destinationCsvStream,
        CancellationToken cancellationToken = default)
    {
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(xlsxStream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException("O arquivo .xlsx enviado está corrompido, protegido por senha ou não é uma planilha OpenXML válida.", ex);
        }

        using (archive)
        {
            if (archive.Entries.Count == 0 || archive.Entries.Count > MaxZipEntries)
            {
                throw new InvalidDataException("Estrutura interna do arquivo .xlsx inválida ou excede o limite de segurança.");
            }

            string worksheetPath = ResolveFirstVisibleWorksheetPath(archive);
            ZipArchiveEntry? worksheetEntry = FindEntryCaseInsensitive(archive, worksheetPath);
            if (worksheetEntry == null)
            {
                throw new InvalidDataException("Não foi possível localizar uma aba de dados válida dentro do arquivo .xlsx.");
            }

            if (worksheetEntry.Length > MaxWorksheetEntryBytes)
            {
                throw new InvalidDataException("A planilha .xlsx descompactada excede o limite máximo de segurança permitido.");
            }

            List<string> sharedStrings = LoadSharedStrings(archive);
            List<CellFormatKind> styleFormats = LoadStyleFormats(archive);

            await WriteWorksheetAsCsvAsync(
                worksheetEntry,
                sharedStrings,
                styleFormats,
                destinationCsvStream,
                cancellationToken);
        }
    }

    private static XmlReaderSettings CreateSafeXmlSettings(long maxChars)
    {
        return new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = maxChars,
            Async = true
        };
    }

    private static ZipArchiveEntry? FindEntryCaseInsensitive(ZipArchive archive, string entryPath)
    {
        string normalizedTarget = NormalizeZipPath(entryPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.Equals(NormalizeZipPath(entry.FullName), normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    private static string NormalizeZipPath(string rawPath)
    {
        string replaced = rawPath.Replace('\\', '/').TrimStart('/');
        string[] segments = replaced.Split('/', StringSplitOptions.RemoveEmptyEntries);
        List<string> stack = new List<string>(segments.Length);
        foreach (string seg in segments)
        {
            if (seg == ".")
            {
                continue;
            }

            if (seg == "..")
            {
                if (stack.Count > 0)
                {
                    stack.RemoveAt(stack.Count - 1);
                }
                continue;
            }

            stack.Add(seg);
        }

        return string.Join("/", stack);
    }

    private static string ResolveFirstVisibleWorksheetPath(ZipArchive archive)
    {
        ZipArchiveEntry? workbookEntry = FindEntryCaseInsensitive(archive, "xl/workbook.xml");
        ZipArchiveEntry? relsEntry = FindEntryCaseInsensitive(archive, "xl/_rels/workbook.xml.rels");

        if (workbookEntry != null && relsEntry != null &&
            workbookEntry.Length <= MaxMetadataEntryBytes &&
            relsEntry.Length <= MaxMetadataEntryBytes)
        {
            Dictionary<string, string> relIdToTarget = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (Stream relStream = relsEntry.Open())
            using (XmlReader relReader = XmlReader.Create(relStream, CreateSafeXmlSettings(MaxMetadataEntryBytes)))
            {
                while (relReader.Read())
                {
                    if (relReader.NodeType == XmlNodeType.Element && relReader.LocalName == "Relationship")
                    {
                        string? id = relReader.GetAttribute("Id");
                        string? target = relReader.GetAttribute("Target");
                        if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(target))
                        {
                            string resolvedTarget = target.StartsWith('/')
                                ? NormalizeZipPath(target)
                                : NormalizeZipPath("xl/" + target);
                            relIdToTarget[id] = resolvedTarget;
                        }
                    }
                }
            }

            string? firstAnyRelId = null;
            string? firstVisibleRelId = null;

            using (Stream wbStream = workbookEntry.Open())
            using (XmlReader wbReader = XmlReader.Create(wbStream, CreateSafeXmlSettings(MaxMetadataEntryBytes)))
            {
                while (wbReader.Read())
                {
                    if (wbReader.NodeType == XmlNodeType.Element && wbReader.LocalName == "sheet")
                    {
                        string? state = wbReader.GetAttribute("state");
                        string? rId = wbReader.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships")
                                      ?? wbReader.GetAttribute("r:id");

                        if (!string.IsNullOrWhiteSpace(rId))
                        {
                            firstAnyRelId ??= rId;
                            bool isHidden = string.Equals(state, "hidden", StringComparison.OrdinalIgnoreCase) ||
                                            string.Equals(state, "veryHidden", StringComparison.OrdinalIgnoreCase);
                            if (!isHidden && firstVisibleRelId == null)
                            {
                                firstVisibleRelId = rId;
                                break;
                            }
                        }
                    }
                }
            }

            string? chosenRelId = firstVisibleRelId ?? firstAnyRelId;
            if (chosenRelId != null && relIdToTarget.TryGetValue(chosenRelId, out string? mappedPath))
            {
                if (FindEntryCaseInsensitive(archive, mappedPath) != null)
                {
                    return mappedPath;
                }
            }
        }

        if (FindEntryCaseInsensitive(archive, "xl/worksheets/sheet1.xml") != null)
        {
            return "xl/worksheets/sheet1.xml";
        }

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string norm = NormalizeZipPath(entry.FullName);
            if (norm.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase) &&
                norm.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                return norm;
            }
        }

        throw new InvalidDataException("Nenhuma planilha (worksheet) foi encontrada dentro do arquivo .xlsx.");
    }

    private static List<string> LoadSharedStrings(ZipArchive archive)
    {
        List<string> list = new List<string>();
        ZipArchiveEntry? sstEntry = FindEntryCaseInsensitive(archive, "xl/sharedStrings.xml");
        if (sstEntry == null)
        {
            return list;
        }

        if (sstEntry.Length > MaxMetadataEntryBytes)
        {
            throw new InvalidDataException("A tabela de textos compartilhados do arquivo .xlsx excede o limite de segurança.");
        }

        using Stream sstStream = sstEntry.Open();
        using XmlReader reader = XmlReader.Create(sstStream, CreateSafeXmlSettings(MaxMetadataEntryBytes));

        StringBuilder currentItem = new StringBuilder();
        bool insideSi = false;
        bool insideT = false;

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                if (reader.LocalName == "si")
                {
                    currentItem.Clear();
                    insideT = false;
                    if (reader.IsEmptyElement)
                    {
                        list.Add(string.Empty);
                        insideSi = false;
                    }
                    else
                    {
                        insideSi = true;
                    }
                }
                else if (insideSi && reader.LocalName == "t" && !reader.IsEmptyElement)
                {
                    insideT = true;
                }
            }
            else if (insideT && (
                reader.NodeType == XmlNodeType.Text ||
                reader.NodeType == XmlNodeType.CDATA ||
                reader.NodeType == XmlNodeType.Whitespace ||
                reader.NodeType == XmlNodeType.SignificantWhitespace))
            {
                currentItem.Append(reader.Value);
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (reader.LocalName == "t")
                {
                    insideT = false;
                }
                else if (reader.LocalName == "si" && insideSi)
                {
                    if (list.Count >= MaxSharedStringsCount)
                    {
                        throw new InvalidDataException("O arquivo .xlsx excede o limite máximo de células de texto suportadas.");
                    }

                    list.Add(currentItem.ToString());
                    insideSi = false;
                    insideT = false;
                }
            }
        }

        return list;
    }

    private static List<CellFormatKind> LoadStyleFormats(ZipArchive archive)
    {
        List<CellFormatKind> xfFormats = new List<CellFormatKind>();
        ZipArchiveEntry? stylesEntry = FindEntryCaseInsensitive(archive, "xl/styles.xml");
        if (stylesEntry == null || stylesEntry.Length > MaxMetadataEntryBytes)
        {
            return xfFormats;
        }

        Dictionary<int, string> customNumFmts = new Dictionary<int, string>();
        using Stream stylesStream = stylesEntry.Open();
        using XmlReader reader = XmlReader.Create(stylesStream, CreateSafeXmlSettings(MaxMetadataEntryBytes));

        bool insideCellXfs = false;

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                if (reader.LocalName == "numFmt")
                {
                    string? idAttr = reader.GetAttribute("numFmtId");
                    string? codeAttr = reader.GetAttribute("formatCode");
                    if (int.TryParse(idAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fmtId) &&
                        !string.IsNullOrWhiteSpace(codeAttr))
                    {
                        customNumFmts[fmtId] = codeAttr;
                    }
                }
                else if (reader.LocalName == "cellXfs")
                {
                    insideCellXfs = !reader.IsEmptyElement;
                }
                else if (insideCellXfs && reader.LocalName == "xf")
                {
                    string? numFmtIdAttr = reader.GetAttribute("numFmtId");
                    int numFmtId = 0;
                    if (!string.IsNullOrWhiteSpace(numFmtIdAttr))
                    {
                        int.TryParse(numFmtIdAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out numFmtId);
                    }

                    xfFormats.Add(ClassifyNumberFormat(numFmtId, customNumFmts));
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "cellXfs")
            {
                insideCellXfs = false;
            }
        }

        return xfFormats;
    }

    private static CellFormatKind ClassifyNumberFormat(int numFmtId, Dictionary<int, string> customNumFmts)
    {
        if (BuiltInDateNumFmtIds.Contains(numFmtId))
        {
            return CellFormatKind.Date();
        }

        if (!customNumFmts.TryGetValue(numFmtId, out string? rawCode) || string.IsNullOrWhiteSpace(rawCode))
        {
            return CellFormatKind.General();
        }

        string firstSection = rawCode.Split(';')[0];
        string stripped = QuotedOrBracketRegex.Replace(firstSection, string.Empty);

        bool hasDateToken = stripped.IndexOfAny(new char[] { 'y', 'Y', 'd', 'D' }) >= 0;
        bool hasNumberPlaceholder = stripped.IndexOfAny(new char[] { '0', '#' }) >= 0;
        if (hasDateToken && !hasNumberPlaceholder)
        {
            return CellFormatKind.Date();
        }

        // Detecta máscaras fiscais brasileiras de zeros à esquerda (ex: "00000000000000", "00.000.000/0000-00", "00000-000")
        bool hasDecimalSeparator = stripped.Contains('.') && !IsBrazilianMaskPunctuation(stripped);
        if (!hasDecimalSeparator && !stripped.Contains('#') && !stripped.Contains('%'))
        {
            int zeroCount = 0;
            bool onlyMaskChars = true;
            foreach (char ch in stripped)
            {
                if (ch == '0')
                {
                    zeroCount++;
                }
                else if (ch != '.' && ch != '-' && ch != '/' && ch != ' ')
                {
                    onlyMaskChars = false;
                    break;
                }
            }

            if (onlyMaskChars && zeroCount >= 8 && zeroCount <= 14)
            {
                return CellFormatKind.ZeroPaddedInteger(zeroCount);
            }
        }

        return CellFormatKind.General();
    }

    private static bool IsBrazilianMaskPunctuation(string formatMask)
    {
        // Máscaras de CNPJ (00.000.000/0000-00) e CPF (000.000.000-00) usam ponto como separador de milhar/bloco junto com hífen ou barra
        return formatMask.Contains('-') || formatMask.Contains('/');
    }

    private static async Task WriteWorksheetAsCsvAsync(
        ZipArchiveEntry worksheetEntry,
        List<string> sharedStrings,
        List<CellFormatKind> styleFormats,
        Stream destinationCsvStream,
        CancellationToken cancellationToken)
    {
        using Stream sheetStream = worksheetEntry.Open();
        using XmlReader reader = XmlReader.Create(sheetStream, CreateSafeXmlSettings(MaxWorksheetEntryBytes));
        using StreamWriter writer = new StreamWriter(
            destinationCsvStream,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            bufferSize: 8192,
            leaveOpen: true);

        int headerColumnCount = 0;
        List<string> rowCells = new List<string>(32);

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "row")
            {
                if (reader.IsEmptyElement)
                {
                    continue;
                }

                rowCells.Clear();
                await ReadRowCellsAsync(reader, sharedStrings, styleFormats, rowCells, cancellationToken);

                bool hasNonWhitespace = false;
                for (int i = 0; i < rowCells.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(rowCells[i]))
                    {
                        hasNonWhitespace = true;
                        break;
                    }
                }

                if (!hasNonWhitespace)
                {
                    continue;
                }

                if (headerColumnCount == 0)
                {
                    // Remove colunas vazias à direita do cabeçalho deixadas por formatação acidental no Excel
                    while (rowCells.Count > 0 && string.IsNullOrWhiteSpace(rowCells[rowCells.Count - 1]))
                    {
                        rowCells.RemoveAt(rowCells.Count - 1);
                    }

                    headerColumnCount = rowCells.Count;
                }
                else
                {
                    while (rowCells.Count > headerColumnCount && string.IsNullOrWhiteSpace(rowCells[rowCells.Count - 1]))
                    {
                        rowCells.RemoveAt(rowCells.Count - 1);
                    }

                    while (rowCells.Count < headerColumnCount)
                    {
                        rowCells.Add(string.Empty);
                    }
                }

                WriteCsvLine(writer, rowCells);
                await writer.WriteLineAsync();
            }
        }

        await writer.FlushAsync(cancellationToken);
    }

    private static async Task ReadRowCellsAsync(
        XmlReader reader,
        List<string> sharedStrings,
        List<CellFormatKind> styleFormats,
        List<string> rowCells,
        CancellationToken cancellationToken)
    {
        int nextColumnIndex = 0;

        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "row")
            {
                break;
            }

            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "c")
            {
                continue;
            }

            string? cellRef = reader.GetAttribute("r");
            string? cellType = reader.GetAttribute("t");
            string? styleIdxAttr = reader.GetAttribute("s");

            int colIndex = ParseColumnIndexFromCellRef(cellRef, nextColumnIndex);
            if (colIndex >= MaxColumnsPerRow)
            {
                if (!reader.IsEmptyElement)
                {
                    await SkipElementAsync(reader);
                }
                continue;
            }

            while (rowCells.Count < colIndex)
            {
                rowCells.Add(string.Empty);
            }

            StringBuilder rawValueBuilder = new StringBuilder();
            StringBuilder inlineText = new StringBuilder();

            if (!reader.IsEmptyElement)
            {
                int cellDepth = reader.Depth;
                bool insideV = false;
                bool insideT = false;

                while (await reader.ReadAsync())
                {
                    if (reader.NodeType == XmlNodeType.EndElement)
                    {
                        if (reader.Depth == cellDepth && reader.LocalName == "c")
                        {
                            break;
                        }

                        if (reader.LocalName == "v")
                        {
                            insideV = false;
                        }
                        else if (reader.LocalName == "t")
                        {
                            insideT = false;
                        }
                    }
                    else if (reader.NodeType == XmlNodeType.Element)
                    {
                        if (reader.LocalName == "v" && !reader.IsEmptyElement)
                        {
                            insideV = true;
                        }
                        else if (reader.LocalName == "t" && !reader.IsEmptyElement)
                        {
                            insideT = true;
                        }
                    }
                    else if (reader.NodeType == XmlNodeType.Text ||
                             reader.NodeType == XmlNodeType.CDATA ||
                             reader.NodeType == XmlNodeType.Whitespace ||
                             reader.NodeType == XmlNodeType.SignificantWhitespace)
                    {
                        if (insideV)
                        {
                            rawValueBuilder.Append(reader.Value);
                        }
                        else if (insideT)
                        {
                            inlineText.Append(reader.Value);
                        }
                    }
                }
            }

            string formattedValue = FormatCellValue(
                cellType,
                styleIdxAttr,
                rawValueBuilder.ToString(),
                inlineText.ToString(),
                sharedStrings,
                styleFormats);

            if (colIndex == rowCells.Count)
            {
                rowCells.Add(formattedValue);
            }
            else
            {
                rowCells[colIndex] = formattedValue;
            }

            nextColumnIndex = colIndex + 1;
        }
    }

    private static async Task SkipElementAsync(XmlReader reader)
    {
        int startDepth = reader.Depth;
        while (await reader.ReadAsync())
        {
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == startDepth)
            {
                break;
            }
        }
    }

    private static int ParseColumnIndexFromCellRef(string? cellRef, int fallbackIndex)
    {
        if (string.IsNullOrWhiteSpace(cellRef))
        {
            return fallbackIndex;
        }

        int col = 0;
        int lettersRead = 0;
        for (int i = 0; i < cellRef.Length; i++)
        {
            char c = cellRef[i];
            if (c >= 'A' && c <= 'Z')
            {
                col = (col * 26) + (c - 'A' + 1);
                lettersRead++;
            }
            else if (c >= 'a' && c <= 'z')
            {
                col = (col * 26) + (c - 'a' + 1);
                lettersRead++;
            }
            else
            {
                break;
            }
        }

        return lettersRead > 0 ? col - 1 : fallbackIndex;
    }

    private static string FormatCellValue(
        string? cellType,
        string? styleIdxAttr,
        string rawValue,
        string inlineText,
        List<string> sharedStrings,
        List<CellFormatKind> styleFormats)
    {
        if (string.Equals(cellType, "inlineStr", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeCellWhitespace(inlineText);
        }

        if (string.Equals(cellType, "s", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sstIdx) &&
                sstIdx >= 0 && sstIdx < sharedStrings.Count)
            {
                return NormalizeCellWhitespace(sharedStrings[sstIdx]);
            }
            return string.Empty;
        }

        if (string.Equals(cellType, "str", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cellType, "e", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeCellWhitespace(rawValue);
        }

        if (string.Equals(cellType, "b", StringComparison.OrdinalIgnoreCase))
        {
            return rawValue == "1" ? "TRUE" : (rawValue == "0" ? "FALSE" : NormalizeCellWhitespace(rawValue));
        }

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return string.Empty;
        }

        CellFormatKind formatKind = CellFormatKind.General();
        if (!string.IsNullOrWhiteSpace(styleIdxAttr) &&
            int.TryParse(styleIdxAttr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int styleIdx) &&
            styleIdx >= 0 && styleIdx < styleFormats.Count)
        {
            formatKind = styleFormats[styleIdx];
        }

        if (formatKind.IsDate &&
            double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double oaSerial) &&
            oaSerial >= 1.0 && oaSerial < 2958466.0)
        {
            DateTime convertedDate = ConvertExcelSerialDate(oaSerial);
            return convertedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (decimal.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal decValue))
        {
            if (formatKind.ZeroPadDigits > 0 && decValue >= 0m && decimal.Truncate(decValue) == decValue)
            {
                string integerStr = decValue.ToString("0", CultureInfo.InvariantCulture);
                return integerStr.PadLeft(formatKind.ZeroPadDigits, '0');
            }

            if (decimal.Truncate(decValue) == decValue)
            {
                return decValue.ToString("0", CultureInfo.InvariantCulture);
            }

            return decValue.ToString("0.############################", CultureInfo.InvariantCulture);
        }

        return NormalizeCellWhitespace(rawValue);
    }

    private static DateTime ConvertExcelSerialDate(double serial)
    {
        // Ajuste histórico do bug de 29/02/1900 do Lotus 1-2-3 / Excel
        double adjustedDays = serial >= 60.0 ? serial - 2.0 : serial - 1.0;
        DateTime epoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return epoch.AddDays(adjustedDays);
    }

    private static string NormalizeCellWhitespace(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Remove quebras de linha internas de célula Excel para manter 1 registro lógico por linha CSV
        if (text.IndexOfAny(new char[] { '\r', '\n' }) >= 0)
        {
            return text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        return text;
    }

    private static void WriteCsvLine(StreamWriter writer, List<string> cells)
    {
        for (int i = 0; i < cells.Count; i++)
        {
            if (i > 0)
            {
                writer.Write(';');
            }

            string val = cells[i];
            if (val.IndexOfAny(new char[] { ';', '"', '\r', '\n' }) >= 0)
            {
                writer.Write('"');
                writer.Write(val.Replace("\"", "\"\""));
                writer.Write('"');
            }
            else
            {
                writer.Write(val);
            }
        }
    }

    private readonly struct CellFormatKind
    {
        public bool IsDate { get; }
        public int ZeroPadDigits { get; }

        private CellFormatKind(bool isDate, int zeroPadDigits)
        {
            IsDate = isDate;
            ZeroPadDigits = zeroPadDigits;
        }

        public static CellFormatKind General() => new CellFormatKind(false, 0);
        public static CellFormatKind Date() => new CellFormatKind(true, 0);
        public static CellFormatKind ZeroPaddedInteger(int digits) => new CellFormatKind(false, digits);
    }
}
