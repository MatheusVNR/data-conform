using System.IO.Compression;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using DataConform.Application.Common.Models;
using DataConform.Application.Files.Dtos;
using DataConform.Application.Services;
using DataConform.Domain.Entities;
using DataConform.Domain.Enums;
using DataConform.Infrastructure.Persistence;
using DataConform.Infrastructure.Services;
using Xunit;

namespace DataConform.UnitTests.Services;

public class XlsxUploadAndValidationTests : IDisposable
{
    private readonly string _tempStoragePath;

    public XlsxUploadAndValidationTests()
    {
        _tempStoragePath = Path.Combine(Path.GetTempPath(), "dataconform_xlsx_test_" + Guid.NewGuid().ToString("N"));
    }

    private DataConformDbContext CreateInMemoryContext()
    {
        DbContextOptions<DataConformDbContext> options = new DbContextOptionsBuilder<DataConformDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        return new DataConformDbContext(options);
    }

    private FileService CreateFileService(DataConformDbContext context)
    {
        Dictionary<string, string?> settings = new Dictionary<string, string?>
        {
            { "FileStorage:BasePath", _tempStoragePath }
        };

        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        LocalFileStorageService storage = new LocalFileStorageService(config);
        CsvValidatorService validator = new CsvValidatorService();
        SubscriptionQuotaService quota = new SubscriptionQuotaService(context);
        TenantAccessService tenantAccess = new TenantAccessService(context);
        AuditService audit = new AuditService(context, tenantAccess);

        return new FileService(context, storage, validator, quota, audit, tenantAccess);
    }

    private static byte[] BuildOpenXmlWorkbook(
        string worksheetXml,
        string? sharedStringsXml = null,
        string? stylesXml = null,
        bool includeHiddenFirstSheet = false)
    {
        using MemoryStream ms = new MemoryStream();
        using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (includeHiddenFirstSheet)
            {
                AddZipTextEntry(zip, "xl/workbook.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                    "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" " +
                    "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                    "<sheets>" +
                    "<sheet name=\"Oculta\" sheetId=\"1\" state=\"hidden\" r:id=\"rId1\"/>" +
                    "<sheet name=\"Clientes BPO\" sheetId=\"2\" r:id=\"rId2\"/>" +
                    "</sheets></workbook>");

                AddZipTextEntry(zip, "xl/_rels/workbook.xml.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                    "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet_hidden.xml\"/>" +
                    "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet_active.xml\"/>" +
                    "</Relationships>");

                AddZipTextEntry(zip, "xl/worksheets/sheet_hidden.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>IGNORAR</t></is></c></row></sheetData></worksheet>");

                AddZipTextEntry(zip, "xl/worksheets/sheet_active.xml", worksheetXml);
            }
            else
            {
                AddZipTextEntry(zip, "xl/workbook.xml",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                    "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" " +
                    "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                    "<sheets><sheet name=\"Planilha1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");

                AddZipTextEntry(zip, "xl/_rels/workbook.xml.rels",
                    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                    "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                    "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
                    "</Relationships>");

                AddZipTextEntry(zip, "xl/worksheets/sheet1.xml", worksheetXml);
            }

            if (sharedStringsXml != null)
            {
                AddZipTextEntry(zip, "xl/sharedStrings.xml", sharedStringsXml);
            }

            if (stylesXml != null)
            {
                AddZipTextEntry(zip, "xl/styles.xml", stylesXml);
            }
        }

        return ms.ToArray();
    }

    private static void AddZipTextEntry(ZipArchive archive, string path, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(path, CompressionLevel.Fastest);
        using Stream entryStream = entry.Open();
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        entryStream.Write(bytes, 0, bytes.Length);
    }

    [Fact]
    public async Task UploadAndValidateXlsx_WithSharedStringsDatesZeroMaskAndSkippedCells_ShouldValidateAccurately()
    {
        using DataConformDbContext context = CreateInMemoryContext();
        FileService fileService = CreateFileService(context);

        Guid userId = Guid.NewGuid();
        Workspace ws = new Workspace
        {
            Id = Guid.NewGuid(),
            Name = "Nuor BPO Test",
            Slug = "nuor-bpo-test",
            OwnerUserId = userId,
            Plan = PlanTier.Professional,
            MonthlyFilesQuota = 500,
            MaxRowsPerFile = 15000
        };
        ImportProject proj = new ImportProject
        {
            Id = Guid.NewGuid(),
            WorkspaceId = ws.Id,
            Workspace = ws,
            Name = "Onboarding ContaAzul",
            TargetSystem = "ContaAzul"
        };
        context.Workspaces.Add(ws);
        context.ImportProjects.Add(proj);
        await context.SaveChangesAsync();

        // Styles:
        // s="0" -> General
        // s="1" -> Custom 164 ("00000000000000" — máscara de 14 zeros no Excel p/ CNPJ iniciado por zero: 06990590000123)
        // s="2" -> Built-in 14 (Data serial Excel 46387 -> 2026-12-31)
        string stylesXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
            "<numFmts count=\"1\"><numFmt numFmtId=\"164\" formatCode=\"00000000000000\"/></numFmts>" +
            "<cellXfs count=\"3\">" +
            "<xf numFmtId=\"0\"/>" +
            "<xf numFmtId=\"164\" applyNumberFormat=\"1\"/>" +
            "<xf numFmtId=\"14\" applyNumberFormat=\"1\"/>" +
            "</cellXfs></styleSheet>";

        string sharedStringsXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" count=\"8\" uniqueCount=\"8\">" +
            "<si><t>codigo_cliente</t></si>" +
            "<si><t>razao_social</t></si>" +
            "<si><t>cnpj_cpf</t></si>" +
            "<si><t>email</t></si>" +
            "<si><t>data_vencimento</t></si>" +
            "<si><t>uf</t></si>" +
            "<si><t>GOOGLE BRASIL INTERNET LTDA</t></si>" +
            "<si><t>financeiro@empresavalida.com.br</t></si>" +
            "</sst>";

        // Row 1: Headers (A1..F1)
        // Row 2: Válido (CNPJ 06990590000123 salvo como número 6990590000123 com máscara s="1", data serial 46387 com s="2" -> 2026-12-31, UF=SP)
        // Row 3: Inválido (D3 email omitido/pulado no XML, CNPJ sem máscara perdeu o zero à esquerda -> 6990590000123 com 13 dígitos, UF=ZZ)
        string worksheetXml =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
            "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>" +
            "<row r=\"1\">" +
            "<c r=\"A1\" t=\"s\"><v>0</v></c>" +
            "<c r=\"B1\" t=\"s\"><v>1</v></c>" +
            "<c r=\"C1\" t=\"s\"><v>2</v></c>" +
            "<c r=\"D1\" t=\"s\"><v>3</v></c>" +
            "<c r=\"E1\" t=\"s\"><v>4</v></c>" +
            "<c r=\"F1\" t=\"s\"><v>5</v></c>" +
            "</row>" +
            "<row r=\"2\">" +
            "<c r=\"A2\" t=\"inlineStr\"><is><t>CA01</t></is></c>" +
            "<c r=\"B2\" t=\"s\"><v>6</v></c>" +
            "<c r=\"C2\" s=\"1\"><v>6990590000123</v></c>" +
            "<c r=\"D2\" t=\"s\"><v>7</v></c>" +
            "<c r=\"E2\" s=\"2\"><v>46387</v></c>" +
            "<c r=\"F2\" t=\"inlineStr\"><is><t>SP</t></is></c>" +
            "</row>" +
            "<row r=\"3\">" +
            "<c r=\"A3\" t=\"inlineStr\"><is><t>CA02</t></is></c>" +
            "<c r=\"B3\" t=\"inlineStr\"><is><t>CLIENTE COM ERROS ME</t></is></c>" +
            "<c r=\"C3\" s=\"0\"><v>6.990590000123E+12</v></c>" +
            "<c r=\"E3\" s=\"2\"><v>46387</v></c>" +
            "<c r=\"F3\" t=\"inlineStr\"><is><t>ZZ</t></is></c>" +
            "</row>" +
            "</sheetData></worksheet>";

        byte[] xlsxBytes = BuildOpenXmlWorkbook(worksheetXml, sharedStringsXml, stylesXml, includeHiddenFirstSheet: true);
        using MemoryStream uploadStream = new MemoryStream(xlsxBytes);

        ServiceResult<ImportFileDto> uploadResult = await fileService.UploadFileAsync(
            proj.Id,
            "clientes_onboarding.xlsx",
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            xlsxBytes.Length,
            uploadStream,
            userId,
            ws.Id);

        Assert.True(uploadResult.IsSuccess);
        Assert.NotNull(uploadResult.Data);
        Assert.Equal("clientes_onboarding.xlsx", uploadResult.Data.OriginalFileName);
        Assert.Equal(2, uploadResult.Data.TotalRows);

        ServiceResult<ValidationReportDto> validateResult = await fileService.ValidateFileAsync(
            uploadResult.Data.Id,
            "codigo_cliente,razao_social,cnpj_cpf,email,uf",
            userId,
            ws.Id);

        Assert.True(validateResult.IsSuccess);
        Assert.NotNull(validateResult.Data);
        Assert.Equal(2, validateResult.Data.TotalRows);
        Assert.Equal(1, validateResult.Data.ValidRows);
        Assert.Equal(1, validateResult.Data.ErrorRows);

        Assert.Contains(validateResult.Data.Issues, i => i.RowNumber == 3 && i.ColumnName == "cnpj_cpf" && i.IssueCode == "INVALID_DOCUMENT_FORMAT");
        Assert.Contains(validateResult.Data.Issues, i => i.RowNumber == 3 && i.ColumnName == "email" && i.IssueCode == "REQUIRED_FIELD_MISSING");
        Assert.Contains(validateResult.Data.Issues, i => i.RowNumber == 3 && i.ColumnName == "uf" && i.IssueCode == "INVALID_UF_CODE");
    }

    [Fact]
    public async Task UploadFileAsync_ExecutableDisguisedAsXlsx_ShouldRejectAndXlsxDisguisedAsCsv_ShouldStillReject()
    {
        using DataConformDbContext context = CreateInMemoryContext();
        FileService fileService = CreateFileService(context);

        Guid userId = Guid.NewGuid();
        Workspace ws = new Workspace
        {
            Id = Guid.NewGuid(),
            Name = "Sec Xlsx Org",
            Slug = "sec-xlsx-org",
            OwnerUserId = userId,
            Plan = PlanTier.Starter,
            MonthlyFilesQuota = 5,
            MaxRowsPerFile = 500
        };
        ImportProject proj = new ImportProject
        {
            Id = Guid.NewGuid(),
            WorkspaceId = ws.Id,
            Workspace = ws,
            Name = "Sec Proj"
        };
        context.Workspaces.Add(ws);
        context.ImportProjects.Add(proj);
        await context.SaveChangesAsync();

        // 1. PE executable renomeado para .xlsx -> rejeitado
        byte[] fakeExe = new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00 };
        using MemoryStream exeAsXlsx = new MemoryStream(fakeExe);
        ServiceResult<ImportFileDto> resExe = await fileService.UploadFileAsync(
            proj.Id,
            "falso.xlsx",
            "application/octet-stream",
            fakeExe.Length,
            exeAsXlsx,
            userId,
            ws.Id);

        Assert.False(resExe.IsSuccess);
        Assert.Equal(ServiceErrorType.Validation, resExe.ErrorType);

        // 2. ZIP comum sem worksheets renomeado para .xlsx -> rejeitado com mensagem limpa
        using MemoryStream nonExcelZipMs = new MemoryStream();
        using (ZipArchive zip = new ZipArchive(nonExcelZipMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddZipTextEntry(zip, "readme.txt", "hello");
        }
        byte[] plainZipBytes = nonExcelZipMs.ToArray();
        using MemoryStream plainZipStream = new MemoryStream(plainZipBytes);

        ServiceResult<ImportFileDto> resPlainZip = await fileService.UploadFileAsync(
            proj.Id,
            "arquivo_zip_comum.xlsx",
            "application/octet-stream",
            plainZipBytes.Length,
            plainZipStream,
            userId,
            ws.Id);

        Assert.False(resPlainZip.IsSuccess);
        Assert.Equal(ServiceErrorType.Validation, resPlainZip.ErrorType);

        // 3. Arquivo ZIP/.xlsx renomeado para .csv -> continua bloqueado pela trava anti-binário do CSV
        using MemoryStream zipAsCsvStream = new MemoryStream(plainZipBytes);
        ServiceResult<ImportFileDto> resZipAsCsv = await fileService.UploadFileAsync(
            proj.Id,
            "disfarcado.csv",
            "text/csv",
            plainZipBytes.Length,
            zipAsCsvStream,
            userId,
            ws.Id);

        Assert.False(resZipAsCsv.IsSuccess);
        Assert.Equal(ServiceErrorType.Validation, resZipAsCsv.ErrorType);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempStoragePath))
        {
            Directory.Delete(_tempStoragePath, recursive: true);
        }
    }
}
