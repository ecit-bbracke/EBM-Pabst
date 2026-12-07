using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using DocumentRagSystem.Core.Interfaces;
using DocumentRagSystem.Core.Models;
using DocumentRagSystem.WebApi.DTOs;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Testcontainers.Qdrant;
using Xunit;

namespace DocumentRagSystem.E2ETests;

public class UploadAndQueryDocumentTests : IClassFixture<WebApplicationFactory<Program>>, IAsyncLifetime
{
    private readonly QdrantContainer _qdrant;
    private bool _dockerAvailable = true;
    private readonly WebApplicationFactory<Program> _factory;
    private HttpClient _client = null!;

    /// <summary>
    /// Set to true or define the environment variable OPEN_PDF_IN_VIEWER=true (or 1)
    /// to automatically open resulting PDF files in the operating system's standard PDF viewer.
    /// </summary>
    public static bool OpenResultingPdfInViewer { get; set; } =
        string.Equals(Environment.GetEnvironmentVariable("OPEN_PDF_IN_VIEWER"), "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Environment.GetEnvironmentVariable("OPEN_PDF_IN_VIEWER"), "1", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Environment.GetEnvironmentVariable("OPEN_RESULTING_PDF"), "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Environment.GetEnvironmentVariable("OPEN_RESULTING_PDF"), "1", StringComparison.OrdinalIgnoreCase);

    public UploadAndQueryDocumentTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
        try
        {
            _qdrant = new QdrantBuilder("qdrant/qdrant:v1.10.0")
                .Build();
        }
        catch
        {
            _dockerAvailable = false;
            _qdrant = null!;
        }
    }

    public async Task InitializeAsync()
    {
        if (_dockerAvailable)
        {
            try
            {
                // 1. Start Qdrant docker container dynamically if Docker is available
                await _qdrant.StartAsync();
            }
            catch
            {
                _dockerAvailable = false;
            }
        }

        // 2. Build the HttpClient, and conditionally override configuration or mock services
        _client = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:IdentityDb", $"Data Source=identity_upload_{Guid.NewGuid():N}.db");

            if (_dockerAvailable)
            {
                var grpcPort = _qdrant.GetMappedPublicPort(6334);
                var qdrantConnectionString = $"http://{_qdrant.Hostname}:{grpcPort}";
                builder.UseSetting("Qdrant:ConnectionString", qdrantConnectionString);
                builder.UseSetting("Qdrant:CollectionName", "e2e-test-collection");
            }

            builder.ConfigureServices(services =>
            {
                var mockEmbedding = new Moq.Mock<IEmbeddingService>();
                mockEmbedding.Setup(x => x.GenerateEmbeddingAsync(Moq.It.IsAny<string>()))
                    .ReturnsAsync(new float[768]);

                var embeddingDescriptor = services.SingleOrDefault(d => d.ServiceType == typeof(IEmbeddingService));
                if (embeddingDescriptor != null) services.Remove(embeddingDescriptor);
                services.AddSingleton<IEmbeddingService>(mockEmbedding.Object);

                var mockLlm = new Moq.Mock<ILlmService>();
                mockLlm.Setup(x => x.GenerateCompletionAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<bool>()))
                    .ReturnsAsync("""
                    {
                      "intent": "SPEC_LOOKUP",
                      "confidence": 0.95,
                      "entities": [],
                      "requested_attributes": [],
                      "constraints": [],
                      "clarification_required": false,
                      "clarification_reason": null
                    }
                    """);
                mockLlm.Setup(x => x.GenerateResponseAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<IEnumerable<DocumentChunk>>()))
                    .ReturnsAsync("This is the main topic response based on uploaded document context.");

                var llmDescriptor = services.SingleOrDefault(d => d.ServiceType == typeof(ILlmService));
                if (llmDescriptor != null) services.Remove(llmDescriptor);
                services.AddSingleton<ILlmService>(mockLlm.Object);

                if (!_dockerAvailable)
                {
                    // Replace the real QdrantVectorStore with an in-memory mock store
                    var storedChunks = new List<DocumentChunk>();
                    var mockStore = new Moq.Mock<IVectorStore>();
                    mockStore.Setup(x => x.AddChunkAsync(Moq.It.IsAny<DocumentChunk>(), Moq.It.IsAny<float[]>(), Moq.It.IsAny<System.Threading.CancellationToken>()))
                        .Callback<DocumentChunk, float[], System.Threading.CancellationToken>((chunk, _, _) => storedChunks.Add(chunk))
                        .Returns(Task.CompletedTask);

                    mockStore.Setup(x => x.AddChunksAsync(Moq.It.IsAny<IEnumerable<(DocumentChunk Chunk, float[] Embedding)>>(), Moq.It.IsAny<System.Threading.CancellationToken>()))
                        .Callback<IEnumerable<(DocumentChunk Chunk, float[] Embedding)>, System.Threading.CancellationToken>((chunks, _) =>
                        {
                            if (chunks != null)
                            {
                                storedChunks.AddRange(chunks.Select(c => c.Chunk));
                            }
                        })
                        .Returns(Task.CompletedTask);

                    mockStore.Setup(x => x.SearchAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<int>(), Moq.It.IsAny<System.Threading.CancellationToken>()))
                        .ReturnsAsync((string _, int limit, System.Threading.CancellationToken _) => storedChunks.Count > 0
                            ? storedChunks.Take(limit > 0 ? limit : 3).ToList()
                            : new List<DocumentChunk> { new("e2e_chunk_0", "e2e_doc_id", "This is the main topic context.", 0) });

                    mockStore.Setup(x => x.GetChunksByDocumentAndIndicesAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<IEnumerable<int>>(), Moq.It.IsAny<System.Threading.CancellationToken>()))
                        .ReturnsAsync((string docId, IEnumerable<int> indices, System.Threading.CancellationToken _) =>
                            storedChunks.Where(c => c.DocumentId == docId && indices.Contains(c.Index)).ToList());

                    mockStore.Setup(x => x.GetAllChunksByDocumentIdAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<System.Threading.CancellationToken>()))
                        .ReturnsAsync((string docId, System.Threading.CancellationToken _) =>
                            storedChunks.Where(c => c.DocumentId == docId).ToList());

                    mockStore.Setup(x => x.GetDocumentsAsync(Moq.It.IsAny<int>(), Moq.It.IsAny<System.Threading.CancellationToken>()))
                        .ReturnsAsync(new List<Document>());

                    var descriptor = services.SingleOrDefault(d => d.ServiceType == typeof(IVectorStore));
                    if (descriptor != null)
                    {
                        services.Remove(descriptor);
                    }
                    services.AddSingleton<IVectorStore>(mockStore.Object);
                }
            });
        }).CreateClient();

        var loginResponse = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest("admin@ebmpabst.dk", "Admin123!"));
        loginResponse.EnsureSuccessStatusCode();
    }

    public async Task DisposeAsync()
    {
        if (_dockerAvailable && _qdrant != null)
        {
            await _qdrant.DisposeAsync();
        }
    }

    private static string GetTestDataPath(string filename)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", filename);
        if (File.Exists(path)) return path;

        var flatPath = Path.Combine(AppContext.BaseDirectory, $"TestData\\{filename}");
        if (File.Exists(flatPath)) return flatPath;

        var repoPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "tests", "TestData", filename));
        if (File.Exists(repoPath)) return repoPath;

        return path;
    }

    [Fact]
    public async Task UploadPdf_ThenQuery_ReturnsRelevantResponse()
    {
        if (!_dockerAvailable) return;

        // Arrange
        var testDataPath = GetTestDataPath("sample.pdf");

        // Assert that the test data actually exists in output directory
        Assert.True(File.Exists(testDataPath), $"Test data PDF not found at: {testDataPath}");

        var pdfContent = await File.ReadAllBytesAsync(testDataPath);

        using var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(pdfContent);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        content.Add(fileContent, "file", "4114N_sample.pdf");

        // Upload and process the PDF
        var uploadResponse = await _client.PostAsync("/api/documents/upload", content);
        uploadResponse.EnsureSuccessStatusCode();

        // Act - Query the processed document
        var queryRequest = new QueryRequest("What are the specifications for 4114N?");
        var queryResponse = await _client.PostAsJsonAsync("/api/query", queryRequest);

        // Assert
        queryResponse.EnsureSuccessStatusCode();
        var result = await queryResponse.Content.ReadFromJsonAsync<QueryResponse>();

        Assert.NotNull(result);
        Assert.NotEmpty(result.Citations);
    }

    [Fact]
    public async Task UploadPdf_ThenQueryInJsonMode_ReturnsBase64Files()
    {
        // Calls the production API directly without uploading any document.
        // Base URL, API key, and question can be configured or overridden via environment variables.
        var baseUrl = Environment.GetEnvironmentVariable("PRODUCTION_API_URL")
                      ?? Environment.GetEnvironmentVariable("EBM_API_URL");
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            // Skip remote production test if no external URL is explicitly configured
            return;
        }

        var apiKey = Environment.GetEnvironmentVariable("EBM_API_KEY")
                     ?? "ebm-rag-secret-api-key-2026";
        var question = Environment.GetEnvironmentVariable("EBM_QUERY_QUESTION")
                       ?? "What are the specifications for K3G560PC0401?";

        using var client = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromMinutes(2) };
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        // Act - Query in JSON mode against production documents (without uploading)
        var queryRequest = new QueryRequest(question, Mode: "json");
        var queryResponse = await client.PostAsJsonAsync("/api/query?mode=json", queryRequest);

        // Assert
        queryResponse.EnsureSuccessStatusCode();
        var result = await queryResponse.Content.ReadFromJsonAsync<JsonQueryResponse>();

        Assert.NotNull(result);
        Assert.False(string.IsNullOrWhiteSpace(result.Response));
        Assert.NotEmpty(result.Files);

        foreach (var file in result.Files)
        {
            Assert.NotEmpty(file.Name);
            Assert.False(string.IsNullOrWhiteSpace(file.Content));

            var decoded = Convert.FromBase64String(file.Content);
            Assert.NotEmpty(decoded);

            // 1. Verify PDF Magic Number Header: "%PDF-"
            Assert.True(decoded.Length > 5);
            Assert.Equal((byte)'%', decoded[0]);
            Assert.Equal((byte)'P', decoded[1]);
            Assert.Equal((byte)'D', decoded[2]);
            Assert.Equal((byte)'F', decoded[3]);
            Assert.Equal((byte)'-', decoded[4]);

            // 2. Verify structural validity by parsing with PdfPig
            using (var pdf = UglyToad.PdfPig.PdfDocument.Open(decoded))
            {
                Assert.NotNull(pdf);
                Assert.True(pdf.NumberOfPages > 0, "Decoded PDF must contain at least 1 readable page.");
            }

            // 3. Optionally open the resulting PDF files in the operating system's standard PDF viewer
            if (OpenResultingPdfInViewer)
            {
                OpenInStandardPdfViewer(decoded, file.Name);
            }
        }
    }

    /// <summary>
    /// Writes the PDF byte array to a temporary file and opens it in the system's default PDF viewer.
    /// </summary>
    public static string OpenInStandardPdfViewer(byte[] pdfBytes, string fileName)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "DocumentRagSystem_PdfViewerTests");
        Directory.CreateDirectory(tempDir);

        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = ".pdf";
        }

        var safeFileName = $"{baseName}_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}{ext}";
        var tempFilePath = Path.Combine(tempDir, safeFileName);
        File.WriteAllBytes(tempFilePath, pdfBytes);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = tempFilePath,
                UseShellExecute = true
            };
            using var process = Process.Start(psi);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[PDF Viewer] Notice: Could not launch standard viewer for '{tempFilePath}': {ex.Message}");
        }

        return tempFilePath;
    }

    [Fact]
    public async Task UploadPdf_WhenNonEnglish_SavesFile_AndSkipsEmbedding()
    {
        // Arrange - generate a genuine German PDF datasheet (German documents are skipped from vector index)
        var pdfBuilder = new UglyToad.PdfPig.Writer.PdfDocumentBuilder();
        var page = pdfBuilder.AddPage(UglyToad.PdfPig.Content.PageSize.A4);
        var font = pdfBuilder.AddStandard14Font(UglyToad.PdfPig.Fonts.Standard14Fonts.Standard14Font.Helvetica);
        page.AddText("Produktdatenblatt und technische Beschreibung. Der Ventilator ist fuer den industriellen Einsatz geeignet. Betriebsdaten und Nennspannung 230V. Foerdervolumen und Drehzahl. Nennspannung Leistung Strom Drehrichtung Abmessungen Kennlinie.", 12, new UglyToad.PdfPig.Core.PdfPoint(50, 700), font);
        var pdfContent = pdfBuilder.Build();

        using var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(pdfContent);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        var nonEnglishFileName = "Data_sheet_DE_-_8300100049.pdf";
        content.Add(fileContent, "file", nonEnglishFileName);

        // Act - Upload the PDF
        var uploadResponse = await _client.PostAsync("/api/documents/upload", content);
        uploadResponse.EnsureSuccessStatusCode();

        var uploadedDoc = await uploadResponse.Content.ReadFromJsonAsync<Document>();
        Assert.NotNull(uploadedDoc);
        Assert.Equal(DocumentStatus.Skipped, uploadedDoc.Status);
        Assert.Equal("de", uploadedDoc.Language);
        Assert.NotNull(uploadedDoc.FilePath);

        // Verify the physical file was saved to the uploads directory
        var cleanFileName = Path.GetFileName(Uri.UnescapeDataString(uploadedDoc.FilePath));
        var uploadsDir = Path.Combine(AppContext.BaseDirectory, "uploads");
        var physicalPath = Path.Combine(uploadsDir, cleanFileName);
        Assert.True(File.Exists(physicalPath), $"Expected file {physicalPath} to exist on disk.");

        // Clean up uploaded test file
        try { File.Delete(physicalPath); } catch { }

        // Verify status endpoint reflects Skipped status and language
        var statusResponse = await _client.GetAsync($"/api/documents/status?fileName={nonEnglishFileName}");
        statusResponse.EnsureSuccessStatusCode();
        var statusResult = await statusResponse.Content.ReadFromJsonAsync<DocumentStatusResponse>();
        Assert.NotNull(statusResult);
        Assert.True(statusResult.HasBeenUploaded);
        Assert.Equal("Skipped", statusResult.Status);
        Assert.Equal("de", statusResult.Language);
    }

    [Fact]
    public async Task Query_WhenReferencedDocumentHasDanishCompanion_IncludesDanishFileReferenceInCitations()
    {
        if (!_dockerAvailable) return;

        // Arrange
        var enDataPath = GetTestDataPath("sample.pdf");
        var daDataPath = GetTestDataPath("sample_da.pdf");

        var enPdfContent = await File.ReadAllBytesAsync(enDataPath);
        var daPdfContent = await File.ReadAllBytesAsync(daDataPath);

        // Upload English PDF (no language code in filename)
        using var contentEn = new MultipartFormDataContent();
        var fileContentEn = new ByteArrayContent(enPdfContent);
        fileContentEn.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        contentEn.Add(fileContentEn, "file", "Art_9293512011-Doc_1001.pdf");
        var uploadEnResponse = await _client.PostAsync("/api/documents/upload", contentEn);
        uploadEnResponse.EnsureSuccessStatusCode();

        // Upload Danish companion PDF (no language code in filename)
        using var contentDa = new MultipartFormDataContent();
        var fileContentDa = new ByteArrayContent(daPdfContent);
        fileContentDa.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        contentDa.Add(fileContentDa, "file", "Art_9293512011-Doc_2002.pdf");
        var uploadDaResponse = await _client.PostAsync("/api/documents/upload", contentDa);
        uploadDaResponse.EnsureSuccessStatusCode();

        // Act - Query
        var queryRequest = new QueryRequest("What is the main topic for 9293512011?");
        var queryResponse = await _client.PostAsJsonAsync("/api/query", queryRequest);

        // Assert
        queryResponse.EnsureSuccessStatusCode();
        var result = await queryResponse.Content.ReadFromJsonAsync<QueryResponse>();
        Assert.NotNull(result);
        Assert.NotEmpty(result.Citations);

        // Verify Danish companion is present in citations
        var danishCitation = result.Citations.FirstOrDefault(c =>
            c.filename.Contains("Art_9293512011-Doc_2002.pdf", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(danishCitation);
        Assert.Equal("da", danishCitation.language);
        Assert.True(danishCitation.isCompanion);
    }

    [Fact]
    public async Task GetUploadFile_ResolvesDocumentWithout404()
    {
        // 1. Upload a compact sample document
        var testDataPath = Path.Combine(AppContext.BaseDirectory, "TestData", "sample.pdf");
        if (!File.Exists(testDataPath))
        {
            testDataPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "TestData", "sample.pdf");
        }
        var pdfContent = await File.ReadAllBytesAsync(testDataPath);

        using var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(pdfContent);
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        content.Add(fileContent, "file", "9694300352_4114N_2H6PU_PDB_EN.pdf");

        var uploadResponse = await _client.PostAsync("/api/documents/upload", content);
        uploadResponse.EnsureSuccessStatusCode();

        // 2. Query /api/documents with category=CompactOrSpecial to get the served FilePath URL
        var docsResponse = await _client.GetAsync("/api/documents?category=CompactOrSpecial");
        docsResponse.EnsureSuccessStatusCode();
        var paged = await docsResponse.Content.ReadFromJsonAsync<PagedResult<Document>>();
        Assert.NotNull(paged);
        Assert.NotEmpty(paged.Items);

        var targetDoc = paged.Items.First(d => d.FileName.Contains("4114"));
        Assert.NotNull(targetDoc.FilePath);

        // 3. Act: Request the FilePath directly via GET /uploads/...
        var downloadResponse = await _client.GetAsync(targetDoc.FilePath);

        // 4. Assert: Must be 200 OK, NOT 404!
        Assert.Equal(System.Net.HttpStatusCode.OK, downloadResponse.StatusCode);
        Assert.Equal("application/pdf", downloadResponse.Content.Headers.ContentType?.MediaType);
    }
}
