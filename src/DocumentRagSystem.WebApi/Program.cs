using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DocumentRagSystem.Core.Interfaces;
using DocumentRagSystem.Core.Models;
using DocumentRagSystem.Core.Services;
using DocumentRagSystem.Infrastructure.Configuration;
using DocumentRagSystem.Infrastructure.Data;
using DocumentRagSystem.Infrastructure.Embeddings;
using DocumentRagSystem.Infrastructure.HealthChecks;
using DocumentRagSystem.Infrastructure.Llm;
using DocumentRagSystem.Infrastructure.Notifications;
using DocumentRagSystem.Infrastructure.Repositories;
using DocumentRagSystem.Infrastructure.Services;
using DocumentRagSystem.Infrastructure.TextExtractors;
using DocumentRagSystem.Infrastructure.VectorStores;
using DocumentRagSystem.WebApi;
using DocumentRagSystem.WebApi.Data;
using DocumentRagSystem.WebApi.DTOs;
using DocumentRagSystem.WebApi.Endpoints;
using DocumentRagSystem.WebApi.HostedServices;
using DocumentRagSystem.WebApi.Middleware;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Add OpenApi / Swagger documentation
builder.Services.AddOpenApi();

// Database & Microsoft Identity Configuration (SQLite with WAL mode interceptor)
var connectionString = builder.Configuration.GetConnectionString("IdentityDb") ?? "Data Source=identity.db";

builder.Services.AddDbContextFactory<ApplicationDbContext>(options =>
{
    options.UseSqlite(connectionString);
    options.AddInterceptors(new SqlitePragmaInterceptor());
});
builder.Services.AddDbContextFactory<DocumentDbContext>(options =>
{
    options.UseSqlite(connectionString);
    options.AddInterceptors(new SqlitePragmaInterceptor());
});

builder.Services.AddScoped(sp =>
    sp.GetRequiredService<IDbContextFactory<ApplicationDbContext>>().CreateDbContext());

builder.Services.AddIdentity<IdentityUser, IdentityRole>(options =>
{
    if (builder.Environment.IsProduction())
    {
        options.Password.RequireDigit = true;
        options.Password.RequireLowercase = true;
        options.Password.RequireUppercase = true;
        options.Password.RequireNonAlphanumeric = true;
        options.Password.RequiredLength = 8;
    }
    else
    {
        options.Password.RequireDigit = false;
        options.Password.RequireLowercase = false;
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequireUppercase = false;
        options.Password.RequiredLength = 6;
    }
    options.SignIn.RequireConfirmedAccount = false;

    // Account Lockout Protection
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.AllowedForNewUsers = true;
})
.AddEntityFrameworkStores<ApplicationDbContext>()
.AddDefaultTokenProviders();

// Configure Authentication Cookies
builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/login.html";
    options.AccessDeniedPath = "/index.html";
    options.Cookie.Name = "EbmRagAuth";
    options.Cookie.HttpOnly = true;
    options.ExpireTimeSpan = TimeSpan.FromDays(7);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = context =>
    {
        var reqPath = context.Request.Path.Value ?? string.Empty;
        if (reqPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
            reqPath.StartsWith("/uploads", StringComparison.OrdinalIgnoreCase) ||
            reqPath.StartsWith("/api/documents/download", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.Redirect($"/login.html?returnUrl={Uri.EscapeDataString(reqPath + context.Request.QueryString)}");
            return Task.CompletedTask;
        }

        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
});

// Configure Hybrid Authentication (Cookie for web portal + API Key for API clients)
builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = "SmartScheme";
    options.DefaultAuthenticateScheme = "SmartScheme";
    options.DefaultChallengeScheme = "SmartScheme";
})
.AddPolicyScheme("SmartScheme", "Cookie or ApiKey", options =>
{
    options.ForwardDefaultSelector = context =>
    {
        var authHeader = context.Request.Headers.Authorization.ToString();
        if (context.Request.Headers.ContainsKey(ApiKeyAuthenticationOptions.HeaderName) ||
            authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            authHeader.StartsWith("ApiKey ", StringComparison.OrdinalIgnoreCase))
        {
            return ApiKeyAuthenticationOptions.DefaultScheme;
        }
        return IdentityConstants.ApplicationScheme;
    };
})
.AddScheme<ApiKeyAuthenticationOptions, ApiKeyAuthenticationHandler>(
    ApiKeyAuthenticationOptions.DefaultScheme,
    options =>
    {
        var config = builder.Configuration;
        var key = config["Authentication:ApiKey"] ?? Environment.GetEnvironmentVariable("API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            key = "ebm-rag-secret-api-key-2026";
        }
        options.ApiKey = key;
    });

builder.Services.AddAuthorization(options =>
{
    // Default policy for general endpoints: requires an authenticated user who is NOT restricted to API key upload scope
    options.DefaultPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .RequireAssertion(ctx =>
        {
            var isApiKey = ctx.User.HasClaim("auth_method", "api_key") ||
                           string.Equals(ctx.User.Identity?.Name, "ApiKeyClient", StringComparison.OrdinalIgnoreCase);
            return !isApiKey;
        })
        .Build();

    // Document upload policy: allows both interactive cookie users and upload-scoped API key clients
    options.AddPolicy("DocumentUploadPolicy", policy =>
    {
        policy.RequireAuthenticatedUser();
    });

    // Query policy: allows both interactive cookie users and authenticated API key clients for programmatic queries
    options.AddPolicy("QueryPolicy", policy =>
    {
        policy.RequireAuthenticatedUser();
    });
});

// Configure HTTP Response Compression (Brotli + Gzip)
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[]
    {
        "application/json",
        "text/plain",
        "text/html"
    });
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
{
    options.Level = System.IO.Compression.CompressionLevel.Fastest;
});
builder.Services.Configure<GzipCompressionProviderOptions>(options =>
{
    options.Level = System.IO.Compression.CompressionLevel.Fastest;
});

// Configure CORS for client-side web apps calling the API
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.SetIsOriginAllowed(_ => true)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

// Register Core & Infrastructure Services
var geminiApiKey = AppConfigurationHelper.GetGeminiApiKey(builder.Configuration);
var geminiEmbeddingModel = builder.Configuration["Gemini:EmbeddingModel"] ?? "gemini-embedding-001";
var geminiLlmModel = builder.Configuration["Gemini:LlmModel"] ?? "gemini-3.6-flash";
var geminiFastLlmModel = builder.Configuration["Gemini:FastLlmModel"] ?? geminiLlmModel;
var qdrantConnString = builder.Configuration["Qdrant:ConnectionString"] ?? "http://localhost:6334";
var qdrantCollection = builder.Configuration["Qdrant:CollectionName"] ?? "document-chunks";
var uploadsDirectory = GetUploadsDirectory(builder.Configuration["Uploads:Directory"]);
if (!Directory.Exists(uploadsDirectory))
{
    try
    {
        Directory.CreateDirectory(uploadsDirectory);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[Warning] Failed to ensure uploads directory '{uploadsDirectory}': {ex.Message}");
    }
}
var servedUploadDirectories = GetServedUploadDirectories(uploadsDirectory).ToList();

// Configure LLM Options
builder.Services.Configure<LlmOptions>(options =>
{
    builder.Configuration.GetSection("Llm").Bind(options);
    if (!string.IsNullOrWhiteSpace(geminiApiKey) &&
        (string.IsNullOrWhiteSpace(options.Gemini.ApiKey) ||
         string.Equals(options.Gemini.ApiKey, "YOUR_GEMINI_API_KEY", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(options.Gemini.ApiKey, "your_gemini_api_key_here", StringComparison.OrdinalIgnoreCase)))
    {
        options.Gemini.ApiKey = geminiApiKey;
    }
});

// Register HttpClient for Gemini
builder.Services.AddHttpClient("GeminiClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(120);
});

builder.Services.AddHttpClient("LocalLlmClient", (sp, client) =>
{
    var opts = sp.GetRequiredService<IOptions<LlmOptions>>().Value.Local;
    if (!string.IsNullOrWhiteSpace(opts.BaseUrl))
    {
        var rawUrl = opts.BaseUrl.Trim();
        if (rawUrl.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            rawUrl = rawUrl.Substring(0, rawUrl.Length - "/v1/chat/completions".Length);
        }
        client.BaseAddress = new Uri(rawUrl.TrimEnd('/') + "/");
    }
    client.Timeout = TimeSpan.FromSeconds(opts.TimeoutSeconds > 0 ? opts.TimeoutSeconds : 60);
});

builder.Services.AddHttpClient("LocalLlmHealthClient", (sp, client) =>
{
    var opts = sp.GetRequiredService<IOptions<LlmOptions>>().Value.Local;
    if (!string.IsNullOrWhiteSpace(opts.BaseUrl))
    {
        var rawUrl = opts.BaseUrl.Trim();
        if (rawUrl.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            rawUrl = rawUrl.Substring(0, rawUrl.Length - "/v1/chat/completions".Length);
        }
        client.BaseAddress = new Uri(rawUrl.TrimEnd('/') + "/");
    }
    client.Timeout = TimeSpan.FromSeconds(3);
});

// Register LLM Resolver & Individual Clients
builder.Services.AddSingleton<GeminiLlmClient>(sp =>
{
    var opts = sp.GetRequiredService<IOptions<LlmOptions>>().Value.Gemini;
    var client = sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeminiClient");
    return new GeminiLlmClient(opts.ApiKey, opts.LlmModel, opts.FastLlmModel, client, sp.GetService<ILogger<GeminiLlmClient>>());
});

builder.Services.AddSingleton<LocalLlmClient>(sp =>
{
    var opts = sp.GetRequiredService<IOptions<LlmOptions>>();
    var clientFactory = sp.GetRequiredService<IHttpClientFactory>();
    return new LocalLlmClient(opts, clientFactory, sp.GetService<ILogger<LocalLlmClient>>());
});

builder.Services.AddSingleton<ILlmClientResolver, LlmClientResolver>(sp =>
    new LlmClientResolver(
        sp.GetRequiredService<IOptions<LlmOptions>>(),
        sp.GetRequiredService<GeminiLlmClient>(),
        sp.GetRequiredService<LocalLlmClient>(),
        sp.GetService<ILoggerFactory>(),
        sp.GetService<ILogger<LlmClientResolver>>()
    ));

builder.Services.AddSingleton<ILlmService, GeminiLlmService>(sp =>
    new GeminiLlmService(
        geminiApiKey,
        geminiLlmModel,
        geminiFastLlmModel,
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeminiClient"),
        sp.GetService<ILogger<GeminiLlmService>>()));

// Register Speech-to-Text Service
builder.Services.AddSingleton<ISpeechToTextService, GeminiSpeechToTextService>(sp =>
    new GeminiSpeechToTextService(
        sp.GetRequiredService<IOptions<LlmOptions>>(),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeminiClient"),
        sp.GetService<ILogger<GeminiSpeechToTextService>>()));

// Register Embedding Service (Using Gemini API with in-memory caching and batching)
builder.Services.AddSingleton<IEmbeddingService, GeminiEmbeddingService>(sp =>
    new GeminiEmbeddingService(
        geminiApiKey,
        geminiEmbeddingModel,
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeminiClient"),
        sp.GetService<ILogger<GeminiEmbeddingService>>()));

// Register Vector Store & Repository
builder.Services.AddSingleton<IVectorStore, QdrantVectorStore>(sp =>
    new QdrantVectorStore(
        qdrantConnString,
        qdrantCollection,
        sp.GetRequiredService<IEmbeddingService>(),
        sp.GetService<ILogger<QdrantVectorStore>>()));

builder.Services.AddSingleton<IDocumentRepository, SqliteDocumentRepository>();
builder.Services.AddSingleton<IFeedbackRepository, SqliteFeedbackRepository>();
builder.Services.Configure<FeedbackNotificationOptions>(
    builder.Configuration.GetSection(FeedbackNotificationOptions.SectionName));
builder.Services.AddSingleton<IEmailTemplateService, EmailTemplateService>();
builder.Services.AddSingleton<IEmailSender, SmtpEmailSender>();
builder.Services.AddSingleton<IFeedbackNotificationService, FeedbackNotificationService>();
builder.Services.AddSingleton<ITextExtractor, PdfTextExtractor>();
builder.Services.AddSingleton<IPdfOptimizer, PdfOptimizer>();
builder.Services.AddSingleton<IChunkingService, ChunkingService>(sp => new ChunkingService(1000, 200));

// Register Language Detector & DocumentProcessor
builder.Services.AddSingleton<ILanguageDetector, DefaultLanguageDetector>(sp =>
    new DefaultLanguageDetector(
        sp.GetService<ILlmClientResolver>(),
        sp.GetService<ILogger<DefaultLanguageDetector>>()));

builder.Services.AddSingleton<IFullTextSearchStore, SqliteFtsStore>();

builder.Services.AddSingleton<IDocumentProcessor, DocumentProcessor>(sp =>
    new DocumentProcessor(
        sp.GetRequiredService<ITextExtractor>(),
        sp.GetRequiredService<IChunkingService>(),
        sp.GetRequiredService<IEmbeddingService>(),
        sp.GetRequiredService<IVectorStore>(),
        sp.GetRequiredService<IDocumentRepository>(),
        sp.GetRequiredService<ILanguageDetector>(),
        sp.GetService<ILogger<DocumentProcessor>>(),
        sp.GetService<IFullTextSearchStore>(),
        uploadsDirectory: uploadsDirectory
    ));

// Set up RAG Orchestrator Layer & ebm-papst Domain Services
var customConvDir = builder.Configuration.GetValue<string>("Conversations:StorageDirectory");
string conversationStorageDir;
if (!string.IsNullOrWhiteSpace(customConvDir))
{
    conversationStorageDir = Path.GetFullPath(customConvDir);
}
else
{
    // Derive from persistent database directory if mounted (e.g. /app/data in Docker Compose)
    var dbConn = builder.Configuration.GetConnectionString("IdentityDb") ?? string.Empty;
    var dbDir = string.Empty;
    if (dbConn.Contains("Data Source=", StringComparison.OrdinalIgnoreCase))
    {
        var rawPath = dbConn.Split("Data Source=")[1].Split(';')[0].Trim();
        dbDir = Path.GetDirectoryName(rawPath);
    }

    if (!string.IsNullOrWhiteSpace(dbDir) && (Directory.Exists(dbDir) || Path.IsPathRooted(dbDir)))
    {
        conversationStorageDir = Path.Combine(dbDir, "conversations");
    }
    else
    {
        conversationStorageDir = Path.Combine(AppContext.BaseDirectory, ".conversations");
    }
}
builder.Services.AddSingleton<IConversationStateStore, FileConversationStateStore>(sp =>
    new FileConversationStateStore(conversationStorageDir));

builder.Services.AddSingleton<IEbmProductCodeParser, EbmProductCodeParser>();
builder.Services.AddSingleton<IConversationalQueryRefiner, ConversationalQueryRefiner>(sp =>
    new ConversationalQueryRefiner(
        sp.GetRequiredService<ILlmClientResolver>(),
        sp.GetService<IEbmProductCodeParser>(),
        sp.GetService<ILogger<ConversationalQueryRefiner>>()));

builder.Services.AddSingleton<IInputGovernor, InputGovernor>(sp =>
    new InputGovernor(
        sp.GetRequiredService<ILlmClientResolver>(),
        sp.GetRequiredService<IEbmProductCodeParser>(),
        sp.GetService<ILogger<InputGovernor>>()));

builder.Services.AddSingleton<IOutputGovernor, OutputGovernor>(sp =>
    new OutputGovernor(
        sp.GetRequiredService<ILlmClientResolver>(),
        sp.GetService<ILogger<OutputGovernor>>()));

builder.Services.AddSingleton<IWorkflowRouter, WorkflowRouter>();

builder.Services.AddSingleton<IEvidenceEvaluator, EvidenceEvaluator>(sp =>
    new EvidenceEvaluator(
        sp.GetRequiredService<ILlmClientResolver>(),
        sp.GetService<ILogger<EvidenceEvaluator>>()));

builder.Services.AddSingleton<IAnswerComposer, AnswerComposer>(sp =>
    new AnswerComposer(
        sp.GetRequiredService<ILlmClientResolver>(),
        sp.GetService<ILogger<AnswerComposer>>()));

builder.Services.AddSingleton<IContextExpander, ContextExpander>();
builder.Services.AddSingleton<IDanishDocumentResolver, DanishDocumentResolver>();

builder.Services.AddSingleton<ITechnicalRagOrchestrator, TechnicalRagOrchestrator>(sp =>
    new TechnicalRagOrchestrator(
        sp.GetRequiredService<IInputGovernor>(),
        sp.GetRequiredService<IWorkflowRouter>(),
        sp.GetRequiredService<IEvidenceEvaluator>(),
        sp.GetRequiredService<IAnswerComposer>(),
        sp.GetRequiredService<IOutputGovernor>(),
        sp.GetRequiredService<ILlmClientResolver>(),
        sp.GetRequiredService<IEbmProductCodeParser>(),
        sp.GetRequiredService<IConversationalQueryRefiner>(),
        sp.GetRequiredService<IConversationStateStore>(),
        sp.GetService<IDocumentRepository>(),
        sp.GetService<IContextExpander>(),
        sp.GetService<ILogger<TechnicalRagOrchestrator>>(),
        sp.GetService<IFullTextSearchStore>()
    ));

// Register Background Queue Channel & Hosted Services
builder.Services.AddSingleton<IDocumentQueue, DocumentQueue>();
builder.Services.AddHostedService<QueuedHostedService>();
builder.Services.AddHostedService<ConversationCleanupHostedService>();
builder.Services.AddHostedService<MaintenanceCleanupHostedService>();

// Register Health Check services
builder.Services.AddHealthChecks()
    .AddCheck<LocalLlmHealthCheck>("local_llm");

// Register Validators
builder.Services.AddValidatorsFromAssemblyContaining<Program>();

// High-performance pooled memory streams for sanitizers and stream processing
builder.Services.AddSingleton<Microsoft.IO.RecyclableMemoryStreamManager>();

// Persist Data Protection keys to survive container rebuilds and prevent cookie invalidation
var keysDir = Directory.Exists("/app/data")
    ? "/app/data/keys"
    : Path.Combine(AppContext.BaseDirectory, "data", "keys");
Directory.CreateDirectory(keysDir);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir))
    .SetApplicationName("DocumentRagSystem");

var app = builder.Build();

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Forwarded Headers for reverse proxies
app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
});

// Global API exception handling with TraceId correlation and structured error reporting
app.UseApiExceptionHandling();

// Sanitize incoming JSON requests (strips non-breaking spaces, unwraps double-serialized payloads)
app.UseJsonSanitizer();

// Security Headers Middleware
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;

    // Do NOT send HTML-oriented Content-Security-Policy on raw PDF downloads or /uploads/!
    // Strict HTML CSP breaks Firefox's internal PDF.js viewer (which needs dynamic font-src data: and worker-src).
    if (path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/uploads", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/api/documents/download", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.Headers["Content-Disposition"] = "inline";
        context.Response.Headers["Content-Type"] = "application/pdf";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Cache-Control"] = "no-cache, must-revalidate";
        context.Response.Headers["Pragma"] = "no-cache";
        await next();
        return;
    }

    context.Response.Headers.Append("X-Content-Type-Options", "nosniff");
    context.Response.Headers.Append("X-Frame-Options", "SAMEORIGIN");
    context.Response.Headers.Append("X-XSS-Protection", "1; mode=block");
    context.Response.Headers.Append("Referrer-Policy", "strict-origin-when-cross-origin");
    context.Response.Headers.Append("Content-Security-Policy",
        "default-src 'self'; " +
        "script-src 'self' 'unsafe-inline' 'unsafe-eval' https://cdn.tailwindcss.com https://cdnjs.cloudflare.com https://cdn.jsdelivr.net; " +
        "style-src 'self' 'unsafe-inline' https://cdnjs.cloudflare.com https://fonts.googleapis.com; " +
        "font-src 'self' data: blob: https://cdnjs.cloudflare.com https://fonts.gstatic.com; " +
        "img-src 'self' data: blob: https:; " +
        "connect-src 'self' ws: wss:; " +
        "frame-src 'self' blob: data:; " +
        "worker-src 'self' blob:; " +
        "frame-ancestors 'self'; " +
        "object-src 'self' blob:;");
    await next();
});

app.UseResponseCompression();
app.UseRouting();
app.UseCors();

// Authentication Middleware
app.UseAuthentication();

// Route Protection Middleware: Protect HTML Pages & Allow Public PDFs
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? string.Empty;

    // Allow public access to login page, authentication endpoints, and public PDF datasheets
    if (path.Equals("/login.html", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("/api/auth/login", StringComparison.OrdinalIgnoreCase) ||
        (path.StartsWith("/uploads", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) ||
        (path.StartsWith("/api/documents/download", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)))
    {
        await next();
        return;
    }

    // Require authentication
    if (context.User.Identity?.IsAuthenticated != true)
    {
        if (path.StartsWith("/api", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var returnUrl = Uri.EscapeDataString(path + context.Request.QueryString);
        context.Response.Redirect($"/login.html?returnUrl={returnUrl}");
        return;
    }

    // Restrict /users.html strictly to Admins
    if (path.Equals("/users.html", StringComparison.OrdinalIgnoreCase))
    {
        if (!UserSecurityHelper.IsUserAdmin(context.User))
        {
            context.Response.Redirect("/index.html");
            return;
        }
    }

    await next();
});

// Authorization Middleware
app.UseAuthorization();

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers["Cache-Control"] = "no-cache, no-store, must-revalidate";
            ctx.Context.Response.Headers["Pragma"] = "no-cache";
            ctx.Context.Response.Headers["Expires"] = "0";
        }
        else if (ctx.File.Name.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                 ctx.File.Name.EndsWith(".css", StringComparison.OrdinalIgnoreCase))
        {
            // Revalidate scripts and stylesheets so client browsers instantly receive updates upon new deployments
            ctx.Context.Response.Headers["Cache-Control"] = "no-cache, must-revalidate";
            ctx.Context.Response.Headers["Pragma"] = "no-cache";
        }
    }
});

// Configure File Providers for Uploads & Data Directories
var uploadFileProviders = new List<IFileProvider>();
foreach (var dir in servedUploadDirectories)
{
    if (Directory.Exists(dir))
    {
        uploadFileProviders.Add(new PhysicalFileProvider(dir));
    }
}

if (uploadFileProviders.Count > 0)
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = uploadFileProviders.Count == 1
            ? uploadFileProviders[0]
            : new CompositeFileProvider(uploadFileProviders),
        RequestPath = "/uploads",
        OnPrepareResponse = ctx =>
        {
            if (ctx.File.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Context.Response.Headers["Content-Disposition"] = $"inline; filename=\"{ctx.File.Name}\"";
                ctx.Context.Response.Headers["Content-Type"] = "application/pdf";
                ctx.Context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                ctx.Context.Response.Headers["Cache-Control"] = "no-cache, must-revalidate";
                ctx.Context.Response.Headers["Pragma"] = "no-cache";
            }
        }
    });
}

// MAP MODULAR ENDPOINTS
app.MapDocumentEndpoints(servedUploadDirectories);
app.MapQueryEndpoints(servedUploadDirectories);
app.MapConversationEndpoints();
app.MapAuthEndpoints();
app.MapFeedbackEndpoints();
app.MapAdminEndpoints(servedUploadDirectories);
app.MapDataberegning();

// HEALTH ENDPOINT
app.MapGet("/health", async (
    IDocumentRepository repository,
    IVectorStore vectorStore,
    IOptions<LlmOptions> llmOptions,
    IFullTextSearchStore? ftsStore) =>
{
    int dbCount = 0;
    try
    {
        var (_, count) = await repository.GetPagedDocumentsAsync(1, 1, null);
        dbCount = count;
    }
    catch { }

    int ftsChunkCount = 0;
    if (ftsStore != null)
    {
        try { ftsChunkCount = await ftsStore.GetIndexedChunkCountAsync(); } catch { }
    }

    int vectorDocCount = 0;
    try
    {
        var vDocs = await vectorStore.GetDocumentsAsync(1);
        vectorDocCount = vDocs.Count();
    }
    catch { }

    var process = System.Diagnostics.Process.GetCurrentProcess();
    var memoryMb = Math.Round(process.WorkingSet64 / (1024.0 * 1024.0), 1);
    var uptime = DateTime.UtcNow - process.StartTime.ToUniversalTime();

    var gitCommit = Environment.GetEnvironmentVariable("BUILD_GIT_COMMIT");
    if (string.IsNullOrWhiteSpace(gitCommit))
    {
        var infoVer = typeof(Program).Assembly
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+');
            if (plusIdx >= 0 && plusIdx < infoVer.Length - 1)
            {
                var sha = infoVer.Substring(plusIdx + 1).Trim();
                gitCommit = sha.Length > 7 ? sha.Substring(0, 7) : sha;
            }
            else if (!infoVer.Contains('+'))
            {
                gitCommit = infoVer.Length > 7 ? infoVer.Substring(0, 7) : infoVer;
            }
        }
    }

    if (string.IsNullOrWhiteSpace(gitCommit))
    {
        gitCommit = builder.Configuration["Build:GitCommit"] ?? "dev";
    }

    var opts = llmOptions.Value;

    return Results.Ok(new
    {
        status = "Healthy",
        gitCommit = gitCommit,
        version = $"v{gitCommit}",
        timestamp = DateTime.UtcNow,
        uptime = $"{uptime.Days}d {uptime.Hours}h {uptime.Minutes}m {uptime.Seconds}s",
        memoryUsageMb = memoryMb,
        databaseDocumentsCount = dbCount,
        ftsChunksCount = ftsChunkCount,
        llmProvider = opts.DefaultProvider,
        geminiModel = opts.Gemini.LlmModel,
        qdrantStatus = "Online"
    });
})
.WithName("HealthCheck");

// Seed default admin user and ensure tables exist safely (concurrency-safe for parallel tests)
await _dbInitLock.WaitAsync();
try
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    try
    {
        await db.Database.EnsureCreatedAsync();
    }
    catch
    {
        // Ignore if tables were created concurrently
    }

    // Ensure all Identity tables and Documents table exist even if database was created by Worker or partially migrated
    try
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS "AspNetRoles" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_AspNetRoles" PRIMARY KEY,
                "Name" TEXT NULL,
                "NormalizedName" TEXT NULL,
                "ConcurrencyStamp" TEXT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "RoleNameIndex" ON "AspNetRoles" ("NormalizedName");

            CREATE TABLE IF NOT EXISTS "AspNetUsers" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_AspNetUsers" PRIMARY KEY,
                "UserName" TEXT NULL,
                "NormalizedUserName" TEXT NULL,
                "Email" TEXT NULL,
                "NormalizedEmail" TEXT NULL,
                "EmailConfirmed" INTEGER NOT NULL,
                "PasswordHash" TEXT NULL,
                "SecurityStamp" TEXT NULL,
                "ConcurrencyStamp" TEXT NULL,
                "PhoneNumber" TEXT NULL,
                "PhoneNumberConfirmed" INTEGER NOT NULL,
                "TwoFactorEnabled" INTEGER NOT NULL,
                "LockoutEnd" TEXT NULL,
                "LockoutEnabled" INTEGER NOT NULL,
                "AccessFailedCount" INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "EmailIndex" ON "AspNetUsers" ("NormalizedEmail");
            CREATE UNIQUE INDEX IF NOT EXISTS "UserNameIndex" ON "AspNetUsers" ("NormalizedUserName");

            CREATE TABLE IF NOT EXISTS "AspNetRoleClaims" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_AspNetRoleClaims" PRIMARY KEY AUTOINCREMENT,
                "RoleId" TEXT NOT NULL CONSTRAINT "FK_AspNetRoleClaims_AspNetRoles_RoleId" REFERENCES "AspNetRoles" ("Id") ON DELETE CASCADE,
                "ClaimType" TEXT NULL,
                "ClaimValue" TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_AspNetRoleClaims_RoleId" ON "AspNetRoleClaims" ("RoleId");

            CREATE TABLE IF NOT EXISTS "AspNetUserClaims" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_AspNetUserClaims" PRIMARY KEY AUTOINCREMENT,
                "UserId" TEXT NOT NULL CONSTRAINT "FK_AspNetUserClaims_AspNetUsers_UserId" REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE,
                "ClaimType" TEXT NULL,
                "ClaimValue" TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_AspNetUserClaims_UserId" ON "AspNetUserClaims" ("UserId");

            CREATE TABLE IF NOT EXISTS "AspNetUserLogins" (
                "LoginProvider" TEXT NOT NULL,
                "ProviderKey" TEXT NOT NULL,
                "ProviderDisplayName" TEXT NULL,
                "UserId" TEXT NOT NULL CONSTRAINT "FK_AspNetUserLogins_AspNetUsers_UserId" REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE,
                CONSTRAINT "PK_AspNetUserLogins" PRIMARY KEY ("LoginProvider", "ProviderKey")
            );
            CREATE INDEX IF NOT EXISTS "IX_AspNetUserLogins_UserId" ON "AspNetUserLogins" ("UserId");

            CREATE TABLE IF NOT EXISTS "AspNetUserRoles" (
                "UserId" TEXT NOT NULL CONSTRAINT "FK_AspNetUserRoles_AspNetUsers_UserId" REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE,
                "RoleId" TEXT NOT NULL CONSTRAINT "FK_AspNetUserRoles_AspNetRoles_RoleId" REFERENCES "AspNetRoles" ("Id") ON DELETE CASCADE,
                CONSTRAINT "PK_AspNetUserRoles" PRIMARY KEY ("UserId", "RoleId")
            );
            CREATE INDEX IF NOT EXISTS "IX_AspNetUserRoles_RoleId" ON "AspNetUserRoles" ("RoleId");

            CREATE TABLE IF NOT EXISTS "AspNetUserTokens" (
                "UserId" TEXT NOT NULL CONSTRAINT "FK_AspNetUserTokens_AspNetUsers_UserId" REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE,
                "LoginProvider" TEXT NOT NULL,
                "Name" TEXT NOT NULL,
                "Value" TEXT NULL,
                CONSTRAINT "PK_AspNetUserTokens" PRIMARY KEY ("UserId", "LoginProvider", "Name")
            );

            CREATE TABLE IF NOT EXISTS "Documents" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_Documents" PRIMARY KEY,
                "FileName" TEXT NOT NULL,
                "FilePath" TEXT NOT NULL,
                "UploadedAt" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "ErrorMessage" TEXT NULL,
                "Language" TEXT NULL,
                "ArticleId" TEXT NULL,
                "SourceDocumentId" TEXT NULL,
                "ProductCode" TEXT NULL,
                "ProductCategory" TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_Documents_FileName" ON "Documents" ("FileName");
            CREATE INDEX IF NOT EXISTS "IX_Documents_ArticleId" ON "Documents" ("ArticleId");
            CREATE INDEX IF NOT EXISTS "IX_Documents_Language" ON "Documents" ("Language");

            CREATE TABLE IF NOT EXISTS "Feedbacks" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_Feedbacks" PRIMARY KEY,
                "UserId" TEXT NOT NULL,
                "UserEmail" TEXT NULL,
                "Comment" TEXT NOT NULL,
                "ContactEmail" TEXT NULL,
                "SearchPrompts" TEXT NULL,
                "AssistantAnswer" TEXT NULL,
                "ConversationId" TEXT NULL,
                "CreatedAt" TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_Feedbacks_UserId" ON "Feedbacks" ("UserId");
            CREATE INDEX IF NOT EXISTS "IX_Feedbacks_CreatedAt" ON "Feedbacks" ("CreatedAt");
        """);

        try
        {
            var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var command = db.Database.GetDbConnection().CreateCommand())
            {
                await db.Database.OpenConnectionAsync();
                command.CommandText = "PRAGMA table_info(\"Documents\");";
                using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    existingColumns.Add(reader.GetString(1));
                }
            }

            if (!existingColumns.Contains("ProductCode"))
            {
                await db.Database.ExecuteSqlRawAsync(@"ALTER TABLE ""Documents"" ADD COLUMN ""ProductCode"" TEXT NULL;");
            }
            if (!existingColumns.Contains("ProductCategory"))
            {
                await db.Database.ExecuteSqlRawAsync(@"ALTER TABLE ""Documents"" ADD COLUMN ""ProductCategory"" TEXT NULL;");
            }
            await db.Database.ExecuteSqlRawAsync(@"CREATE INDEX IF NOT EXISTS ""IX_Documents_ProductCode"" ON ""Documents"" (""ProductCode"");");
        }
        catch { }
    }
    catch
    {
        // Ignore if executed concurrently
    }

    try
    {
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        if (!await roleManager.RoleExistsAsync("Admin"))
        {
            await roleManager.CreateAsync(new IdentityRole("Admin"));
        }

        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var adminEmail = builder.Configuration["Admin:Email"] ?? "admin@ebmpabst.dk";
        var defaultUser = await userManager.FindByEmailAsync(adminEmail);
        if (defaultUser == null)
        {
            var adminPassword = builder.Configuration["Admin:InitialPassword"]
                ?? Environment.GetEnvironmentVariable("ADMIN_INITIAL_PASSWORD");

            if (string.IsNullOrWhiteSpace(adminPassword))
            {
                if (app.Environment.IsProduction())
                {
                    // Generate cryptographically secure one-time bootstrap password in production
                    adminPassword = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)) + "!Aa1";
                    app.Logger.LogWarning("SECURITY ALERT: Admin initial password was not configured via 'Admin:InitialPassword' or 'ADMIN_INITIAL_PASSWORD'. Generated one-time bootstrap password: {BootstrapPassword}. Change immediately upon first login.", adminPassword);
                }
                else
                {
                    adminPassword = "Admin123!";
                }
            }

            defaultUser = new IdentityUser
            {
                UserName = adminEmail,
                Email = adminEmail,
                EmailConfirmed = true
            };
            var result = await userManager.CreateAsync(defaultUser, adminPassword);
            if (result.Succeeded)
            {
                await userManager.AddToRoleAsync(defaultUser, "Admin");
                app.Logger.LogInformation("Default admin user created and assigned Admin role: {Email}", adminEmail);
            }
            else
            {
                app.Logger.LogWarning("Failed to create default admin user: {Errors}", string.Join(", ", result.Errors.Select(e => e.Description)));
            }
        }
        else
        {
            if (!await userManager.IsInRoleAsync(defaultUser, "Admin"))
            {
                await userManager.AddToRoleAsync(defaultUser, "Admin");
            }
        }
    }
    catch
    {
        // Safe concurrency handling
    }
}
finally
{
    _dbInitLock.Release();
}

// Resume unfinished background uploads on startup once consumer hosted services are running
app.Lifetime.ApplicationStarted.Register(() =>
{
    _ = Task.Run(async () =>
    {
        try
        {
            TechnicalRagOrchestrator.InvalidateQueryCache();
            using var startupScope = app.Services.CreateScope();
            var repo = startupScope.ServiceProvider.GetService<IDocumentRepository>();
            var queue = startupScope.ServiceProvider.GetService<IDocumentQueue>();
            var processor = startupScope.ServiceProvider.GetService<IDocumentProcessor>();
            if (repo != null && queue != null && processor != null)
            {
                var allDocs = await repo.GetAllDocumentsAsync();
                var unfinishedDocs = allDocs?.Where(d => d.Status == DocumentStatus.Pending || d.Status == DocumentStatus.Processing).ToList();
                if (unfinishedDocs != null && unfinishedDocs.Count > 0)
                {
                    // Group unfinished jobs by target document identity. If multiple pending/processing jobs target the same document,
                    // discard older superseded jobs and keep only the newest one.
                    var grouped = unfinishedDocs
                        .GroupBy(d => d.Id.StartsWith("replacement_") && !string.IsNullOrWhiteSpace(d.SourceDocumentId)
                            ? d.SourceDocumentId!
                            : d.Id)
                        .ToList();

                    var jobsToRun = new List<Document>();
                    foreach (var group in grouped)
                    {
                        var orderedGroup = group.OrderBy(d => d.UploadedAt).ToList();
                        var newestJob = orderedGroup.Last();
                        jobsToRun.Add(newestJob);

                        // Discard and clean up older superseded jobs
                        foreach (var superseded in orderedGroup.Take(orderedGroup.Count - 1))
                        {
                            app.Logger.LogInformation(
                                "Discarding superseded background job {JobId} for target document {TargetId} (superseded by {NewestJobId})",
                                superseded.Id, group.Key, newestJob.Id);

                            if (superseded.Id.StartsWith("replacement_"))
                            {
                                try { await repo.DeleteDocumentAsync(superseded.Id); } catch { }
                            }
                            else
                            {
                                await repo.UpdateDocumentStatusAsync(superseded.Id, DocumentStatus.Failed, errorMessage: "Jobbet blev overflødiggjort af en nyere erstatningsupload.");
                            }

                            if (!string.IsNullOrWhiteSpace(superseded.FilePath) && File.Exists(superseded.FilePath))
                            {
                                try { File.Delete(superseded.FilePath); } catch { }
                            }
                        }
                    }

                    // Process remaining distinct jobs chronologically
                    jobsToRun = jobsToRun.OrderBy(d => d.UploadedAt).ToList();

                    var servedUploads = GetServedUploadDirectories(uploadsDirectory);
                    foreach (var doc in jobsToRun)
                    {
                        var isReplacement = doc.Id.StartsWith("replacement_") && !string.IsNullOrWhiteSpace(doc.SourceDocumentId);
                        var targetDocId = isReplacement ? doc.SourceDocumentId! : doc.Id;
                        var jobId = doc.Id;

                        string? physicalFilePath = null;
                        if (!string.IsNullOrWhiteSpace(doc.FilePath) && File.Exists(doc.FilePath))
                        {
                            physicalFilePath = doc.FilePath;
                        }
                        else
                        {
                            foreach (var uploadDir in servedUploads)
                            {
                                var candidate = Path.Combine(uploadDir, Path.GetFileName(doc.FilePath ?? string.Empty));
                                if (File.Exists(candidate))
                                {
                                    physicalFilePath = candidate;
                                    break;
                                }
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(physicalFilePath) && File.Exists(physicalFilePath))
                        {
                            var resolvedPath = physicalFilePath;
                            app.Logger.LogInformation("Resuming unfinished background upload on startup: {FileName} (ID: {DocumentId})", doc.FileName, targetDocId);
                            await queue.QueueBackgroundWorkItemAsync(async token =>
                            {
                                try
                                {
                                    await using (var stream = File.OpenRead(resolvedPath))
                                    {
                                        await processor.ProcessPdfAsync(stream, doc.FileName, targetDocId, token);
                                    }
                                    if (isReplacement)
                                    {
                                        try { await repo.DeleteDocumentAsync(jobId); } catch { }
                                    }

                                    Program.DirFileCache.Clear();
                                    TechnicalRagOrchestrator.InvalidateQueryCache();
                                }
                                catch (Exception ex)
                                {
                                    app.Logger.LogError(ex, "Failed to process resumed background document: {FileName}", doc.FileName);
                                }
                            });
                        }
                        else
                        {
                            app.Logger.LogWarning("Marking abandoned unfinished document as Failed (physical file missing on startup): {FileName} (ID: {DocumentId})", doc.FileName, doc.Id);
                            await repo.UpdateDocumentStatusAsync(doc.Id, DocumentStatus.Failed, errorMessage: "Behandlingen blev afbrudt under genstart, og kildestien kunne ikke findes.");
                        }
                    }
                }

                // Automatic startup indexing of previously Skipped Danish documents that are now supported
                try
                {
                    var danishSkippedDocs = allDocs?.Where(d =>
                        d.Status == DocumentStatus.Skipped &&
                        string.Equals(d.Language, "da", StringComparison.OrdinalIgnoreCase)).ToList();

                    if (danishSkippedDocs != null && danishSkippedDocs.Count > 0)
                    {
                        var servedUploads = GetServedUploadDirectories(uploadsDirectory);
                        foreach (var doc in danishSkippedDocs)
                        {
                            string? resolvedPath = null;
                            if (!string.IsNullOrWhiteSpace(doc.FilePath) && File.Exists(doc.FilePath))
                            {
                                resolvedPath = doc.FilePath;
                            }
                            else
                            {
                                foreach (var uploadDir in servedUploads)
                                {
                                    var candidate = Path.Combine(uploadDir, Path.GetFileName(doc.FilePath ?? string.Empty));
                                    if (File.Exists(candidate)) { resolvedPath = candidate; break; }
                                    var candidateByName = Path.Combine(uploadDir, doc.FileName);
                                    if (File.Exists(candidateByName)) { resolvedPath = candidateByName; break; }
                                }
                            }

                            if (!string.IsNullOrWhiteSpace(resolvedPath) && File.Exists(resolvedPath))
                            {
                                var docToProcess = doc;
                                var targetPath = resolvedPath;
                                app.Logger.LogInformation("Automatic startup indexing of previously skipped Danish document: {FileName} (ID: {DocumentId})", docToProcess.FileName, docToProcess.Id);
                                await queue.QueueBackgroundWorkItemAsync(async token =>
                                {
                                    try
                                    {
                                        await using var stream = File.OpenRead(targetPath);
                                        await processor.ProcessPdfAsync(stream, docToProcess.FileName, docToProcess.Id, token);
                                        Program.DirFileCache.Clear();
                                        TechnicalRagOrchestrator.InvalidateQueryCache();
                                    }
                                    catch (Exception ex)
                                    {
                                        app.Logger.LogError(ex, "Failed to index previously skipped Danish document: {FileName}", docToProcess.FileName);
                                    }
                                });
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    app.Logger.LogWarning(ex, "Failed during startup check of previously skipped Danish documents.");
                }

                // Automatic startup sync of missing catalog documents from data/Generelt
                try
                {
                    var servedUploads = GetServedUploadDirectories(uploadsDirectory);
                    var dataGenereltDirs = servedUploads
                        .Where(d => d.EndsWith("Generelt", StringComparison.OrdinalIgnoreCase) || d.Contains("Generelt"))
                        .Where(Directory.Exists)
                        .ToList();

                    foreach (var gDir in dataGenereltDirs)
                    {
                        var pdfFiles = Directory.GetFiles(gDir, "*.pdf", SearchOption.AllDirectories);
                        foreach (var pdfFile in pdfFiles)
                        {
                            var fn = Path.GetFileName(pdfFile);
                            var isAlreadyProcessed = allDocs?.Any(d =>
                                string.Equals(d.FileName, fn, StringComparison.OrdinalIgnoreCase) &&
                                d.Status == DocumentStatus.Processed) ?? false;

                            if (!isAlreadyProcessed)
                            {
                                app.Logger.LogInformation("Automatic startup indexing of catalog document: {FileName} from {Dir}", fn, gDir);
                                var targetFile = pdfFile;
                                await queue.QueueBackgroundWorkItemAsync(async token =>
                                {
                                    try
                                    {
                                        await using var stream = File.OpenRead(targetFile);
                                        await processor.ProcessPdfAsync(stream, fn, cancellationToken: token);
                                        Program.DirFileCache.Clear();
                                        TechnicalRagOrchestrator.InvalidateQueryCache();
                                    }
                                    catch (Exception ex)
                                    {
                                        app.Logger.LogError(ex, "Failed to auto-index catalog document: {FileName}", fn);
                                    }
                                });
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    app.Logger.LogWarning(ex, "Failed during startup check of data/Generelt catalog documents.");
                }

                // Automatic startup backfill of missing electrical metadata for processed documents
                try
                {
                    var docsMissingElectrical = allDocs?.Where(d =>
                        d.Status == DocumentStatus.Processed &&
                        (string.IsNullOrWhiteSpace(d.Phase) || string.IsNullOrWhiteSpace(d.NominalVoltage) ||
                         !d.MinVoltage.HasValue || !d.MaxVoltage.HasValue || !d.DiameterMm.HasValue ||
                         (d.Phase == "3~" && d.ProductCode != null && (d.ProductCode.Contains("4E") || d.ProductCode.Contains("2E") || d.ProductCode.Contains("6E"))) ||
                         (d.Phase == "3~" && d.FileName != null && (d.FileName.Contains("8300100757") || d.FileName.Contains("VBH0280CSPFS"))))).ToList();

                    if (docsMissingElectrical != null && docsMissingElectrical.Count > 0)
                    {
                        var textExtractor = startupScope.ServiceProvider.GetService<ITextExtractor>();
                        var vectorStore = startupScope.ServiceProvider.GetService<IVectorStore>();
                        if (textExtractor != null || vectorStore != null)
                        {
                            var servedUploads = GetServedUploadDirectories(uploadsDirectory);
                            var codeParser = new EbmProductCodeParser();
                            var updates = new List<DocumentMetadataUpdate>();

                            foreach (var doc in docsMissingElectrical)
                            {
                                string? resolvedPath = null;
                                if (!string.IsNullOrWhiteSpace(doc.FilePath) && File.Exists(doc.FilePath))
                                {
                                    resolvedPath = doc.FilePath;
                                }
                                else
                                {
                                    foreach (var uploadDir in servedUploads)
                                    {
                                        var candidate = Path.Combine(uploadDir, Path.GetFileName(doc.FilePath ?? string.Empty));
                                        if (File.Exists(candidate)) { resolvedPath = candidate; break; }
                                        var candidateByName = Path.Combine(uploadDir, doc.FileName);
                                        if (File.Exists(candidateByName)) { resolvedPath = candidateByName; break; }
                                    }
                                }

                                string? text = null;
                                if (!string.IsNullOrWhiteSpace(resolvedPath) && File.Exists(resolvedPath) && textExtractor != null)
                                {
                                    try
                                    {
                                        using var fs = new FileStream(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                                        text = await textExtractor.ExtractTextAsync(fs);
                                    }
                                    catch { }
                                }

                                if (string.IsNullOrWhiteSpace(text) && vectorStore != null)
                                {
                                    try
                                    {
                                        var chunks = (await vectorStore.GetAllChunksByDocumentIdAsync(doc.Id)).ToList();
                                        if (chunks.Count > 0)
                                        {
                                            text = string.Join("\n", chunks.Take(4).Select(c => c.Text));
                                        }
                                    }
                                    catch { }
                                }

                                var extractedProducts = codeParser.ExtractProductsFromText(doc.FileName);
                                if (extractedProducts.Count == 0 && !string.IsNullOrWhiteSpace(text))
                                {
                                    extractedProducts = codeParser.ExtractProductsFromText(text!.Substring(0, Math.Min(text.Length, 3000)));
                                }
                                var bestProduct = extractedProducts.FirstOrDefault();

                                var techMeta = TechnicalMetadataExtractor.Extract(text, doc.FileName, bestProduct);
                                if (!string.IsNullOrWhiteSpace(techMeta.Phase) || !string.IsNullOrWhiteSpace(techMeta.NominalVoltage) || !string.IsNullOrWhiteSpace(techMeta.ProductCode) || techMeta.PowerWatts.HasValue)
                                {
                                    updates.Add(new DocumentMetadataUpdate(
                                        Id: doc.Id,
                                        ProductCode: techMeta.ProductCode ?? doc.ProductCode,
                                        ProductCategory: techMeta.ProductCategory ?? doc.ProductCategory,
                                        Phase: techMeta.Phase ?? doc.Phase,
                                        NominalVoltage: techMeta.NominalVoltage ?? doc.NominalVoltage,
                                        VoltageRange: techMeta.VoltageRange ?? doc.VoltageRange,
                                        PowerWatts: techMeta.PowerWatts ?? doc.PowerWatts,
                                        DiameterMm: techMeta.DiameterMm ?? doc.DiameterMm ?? bestProduct?.ImpellerDiameterMm,
                                        MinVoltage: techMeta.MinVoltage ?? doc.MinVoltage,
                                        MaxVoltage: techMeta.MaxVoltage ?? doc.MaxVoltage
                                    ));
                                }
                            }

                            if (updates.Count > 0)
                            {
                                await repo.BatchUpdateMetadataAsync(updates);
                                app.Logger.LogInformation("Startup backfill populated electrical metadata for {Count} existing documents.", updates.Count);
                                TechnicalRagOrchestrator.InvalidateQueryCache();
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    app.Logger.LogWarning(ex, "Failed to run startup electrical metadata backfill.");
                }
            }
        }
        catch (Exception ex)
        {
            app.Logger.LogWarning(ex, "Failed to check or resume pending background uploads on startup.");
        }
    });
});

app.Run();

static string GetUploadsDirectory(string? configuredUploadsDirectory)
{
    return string.IsNullOrWhiteSpace(configuredUploadsDirectory)
        ? Path.Combine(AppContext.BaseDirectory, "uploads")
        : Path.GetFullPath(configuredUploadsDirectory);
}

static IEnumerable<string> GetServedUploadDirectories(string uploadsDirectory)
{
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    if (!string.IsNullOrWhiteSpace(uploadsDirectory))
    {
        if (!Directory.Exists(uploadsDirectory))
        {
            try { Directory.CreateDirectory(uploadsDirectory); } catch { }
        }
        if (seen.Add(uploadsDirectory))
        {
            yield return uploadsDirectory;
        }
    }

    var workerUploadsDirectory = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory,
        "..",
        "..",
        "..",
        "..",
        "DocumentRagSystem.Worker",
        "bin",
#if DEBUG
        "Debug",
#else
        "Release",
#endif
        "net10.0",
        "uploads"));

    if (Directory.Exists(workerUploadsDirectory) && seen.Add(workerUploadsDirectory))
    {
        yield return workerUploadsDirectory;
    }

    // Include data and data/Generelt directories
    var searchDirs = new[]
    {
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "data")),
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "data", "Generelt")),
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "data")),
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "data", "Generelt")),
        Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "uploads"))
    };

    foreach (var dir in searchDirs)
    {
        if (Directory.Exists(dir) && seen.Add(dir))
        {
            yield return dir;
        }
    }
}

// Required to make Program class visible to integration/E2E test project
public partial class Program
{
    private static readonly SemaphoreSlim _dbInitLock = new(1, 1);
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime CachedAt, HashSet<string> Files)> DirFileCache = new(StringComparer.OrdinalIgnoreCase);
    public static readonly JsonSerializerOptions JsonCamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string CleanLatexMath(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        var result = text;
        // Unpack \text{...}, \mathrm{...}, \mathbf{...}
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\(text|mathrm|mathbf)\{([^{}]+)\}", "$2");

        // Replace LaTeX symbols
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\pm\b", "±");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\mp\b", "∓");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\times\b", "×");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\cdot\b", "·");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\approx\b", "≈");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\neq\b", "≠");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\(le|leq)\b", "≤");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\(ge|geq)\b", "≥");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\degree\b", "°");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\mu\b", "µ");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\Omega\b", "Ω");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\Delta\b", "Δ");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\pi\b", "π");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\\infty\b", "∞");

        // Subscripts and superscripts
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\^3(?!\d)", "³");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\^2(?!\d)", "²");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"_\{([^{}]+)\}", "_$1");

        // Strip enclosing math delimiters: $$...$$ and $...$
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\$\$([\s\S]*?)\$\$", "$1");
        result = System.Text.RegularExpressions.Regex.Replace(result, @"\$([^\$\n]+?)\$", "$1");

        return result;
    }
}
