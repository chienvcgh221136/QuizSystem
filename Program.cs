using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using QuizApi.Models;

var builder = WebApplication.CreateBuilder(args);

// Thiết lập WebRootPath rõ ràng để UseStaticFiles() hoạt động đúng
var webRootPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
Directory.CreateDirectory(Path.Combine(webRootPath, "uploads", "question-images"));
builder.WebHost.UseWebRoot(webRootPath);

DotNetEnv.Env.Load();

builder.Services.AddCors(options =>
{
    options.AddPolicy("QuizChatPolicy", policy =>
    {
        policy.WithOrigins(
                "http://localhost:5002",  // QuizChat frontend (fixed)
                "http://localhost:5173",  // QuizSystemApp frontend
                "http://localhost:5174",
                "http://localhost:5175",
                "http://localhost:5176",
                "http://localhost:3000",
                "https://quiz-system-fe-eta.vercel.app"
              )
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

builder.Services.AddControllers();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "QuizApi", Version = "v1" });
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = "Nhập Token theo dạng: Bearer {token}",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            new string[] {}
        }
    });
});

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        var primaryIssuer = Environment.GetEnvironmentVariable("JWT_ISSUER") ?? builder.Configuration["JwtSettings:Issuer"];
        var externalIssuer = Environment.GetEnvironmentVariable("EXTERNAL_JWT_ISSUER") ?? builder.Configuration["JwtSettings:ExternalIssuer"];
        var validIssuers = new[] { primaryIssuer, externalIssuer }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToArray();

        var primaryAudience = Environment.GetEnvironmentVariable("JWT_AUDIENCE") ?? builder.Configuration["JwtSettings:Audience"];
        var externalAudience = Environment.GetEnvironmentVariable("EXTERNAL_JWT_AUDIENCE") ?? builder.Configuration["JwtSettings:ExternalAudience"];
        var validAudiences = new[] { primaryAudience, externalAudience }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToArray();

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,

            ValidIssuers = validIssuers,
            ValidAudiences = validAudiences,

            IssuerSigningKeyResolver = (token, securityToken, kid, parameters) =>
            {
                var keys = new List<Microsoft.IdentityModel.Tokens.SecurityKey>();

                var quizChatKey = Environment.GetEnvironmentVariable("JWT_SECRET_KEY")
                    ?? builder.Configuration["JwtSettings:SecretKey"];
                if (!string.IsNullOrWhiteSpace(quizChatKey))
                {
                    keys.Add(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(quizChatKey)));
                }

                var externalKey = Environment.GetEnvironmentVariable("EXTERNAL_JWT_SECRET_KEY")
                    ?? builder.Configuration["JwtSettings:ExternalSecretKey"];
                if (!string.IsNullOrWhiteSpace(externalKey))
                {
                    keys.Add(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(externalKey)));
                }

                return keys;
            }
        };

        ConfigureJwtTokenValidationEvents(options);
    });

builder.Services.AddDbContext<QuizDbContext>(options =>
    options.UseSqlServer(Environment.GetEnvironmentVariable("DB_CONNECTION_STRING") ?? builder.Configuration.GetConnectionString("DefaultConnection")));

// Cấu hình & kiểm tra AI Resilience (Groq + Gemini Fallback, Bulkhead, Daily Quota, Cache) lúc khởi động
var aiResilienceOptions = QuizApi.Services.AiResilienceOptions.FromConfiguration(builder.Configuration);
QuizApi.Services.AiConfigurationValidator.Validate(aiResilienceOptions);
builder.Services.AddSingleton(aiResilienceOptions);

// Named HttpClient cho GroqService và GeminiFallbackService với timeout 5 phút (300s > VisionTotalTimeout 270s)
builder.Services.AddHttpClient("GroqClient", client =>
{
    client.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddHttpClient("GeminiClient", client =>
{
    client.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddHttpClient(QuizApi.Services.Tutor.TutorPromptGuardService.HttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(5);
});
// HttpClient chuyên biệt cho khôi phục ảnh Cloudinary an toàn (chặn redirect + giới hạn timeout 10s)
builder.Services.AddHttpClient(QuizApi.Controllers.ChatbotController.SafeImageHttpClientName, client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false
});
builder.Services.AddHttpClient();
builder.Services.AddMemoryCache();
// In-memory trackers/caches cho deployment 1 backend instance
builder.Services.AddSingleton(sp => new QuizApi.Services.GroqQuotaTracker(sp.GetRequiredService<QuizApi.Services.AiResilienceOptions>()));
builder.Services.AddSingleton<QuizApi.Services.ProviderHealthTracker>();
builder.Services.AddSingleton<QuizApi.Services.GeminiBulkhead>();
builder.Services.AddSingleton<QuizApi.Services.UserAiDailyQuotaService>();
builder.Services.AddSingleton<QuizApi.Services.WrongQuestionAiCacheService>();
builder.Services.AddSingleton<QuizApi.Services.IAiUsageLogger, QuizApi.Services.StructuredAiUsageLogger>();
builder.Services.AddScoped<QuizApi.Services.ITokenRevocationService, QuizApi.Services.TokenRevocationService>();
builder.Services.AddHostedService<QuizApi.Services.RevokedTokenCleanupService>();
builder.Services.AddScoped(sp => new QuizApi.Services.GroqService(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("GroqClient"),
    sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<QuizApi.Services.GroqQuotaTracker>(),
    sp.GetRequiredService<QuizApi.Services.AiResilienceOptions>()));
builder.Services.AddScoped(sp => new QuizApi.Services.GeminiFallbackService(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeminiClient"),
    sp.GetRequiredService<QuizApi.Services.AiResilienceOptions>(),
    sp.GetRequiredService<QuizApi.Services.GeminiBulkhead>()));
builder.Services.AddScoped<QuizApi.Services.ResilientAiClient>();
builder.Services.AddScoped<QuizApi.Services.IGroqChatClient>(sp => sp.GetRequiredService<QuizApi.Services.ResilientAiClient>());
builder.Services.AddScoped<QuizApi.Services.IGroqVisionClient>(sp => sp.GetRequiredService<QuizApi.Services.ResilientAiClient>());
builder.Services.AddScoped<QuizApi.Services.IGroqTutorClient>(sp => sp.GetRequiredService<QuizApi.Services.ResilientAiClient>());
builder.Services.AddScoped<QuizApi.Services.IVisionBatchingPolicy>(sp => sp.GetRequiredService<QuizApi.Services.ResilientAiClient>());
builder.Services.AddScoped<QuizApi.Services.FileParserService>();
builder.Services.AddScoped<QuizApi.Services.WrongQuestionService>();
builder.Services.AddScoped<QuizApi.Services.ExamAssignmentSyncService>();
builder.Services.AddScoped<QuizApi.Services.ExamSessionFinalizationService>();
builder.Services.AddSingleton<QuizApi.Services.Tutor.ActiveUserAiRegistry>();
builder.Services.AddSingleton<QuizApi.Services.Tutor.TutorLiveRunHub>();
builder.Services.AddSingleton<QuizApi.Services.Tutor.TutorLayer1CacheService>();
builder.Services.AddSingleton(sp => new QuizApi.Services.Tutor.TutorPromptGuardService(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(QuizApi.Services.Tutor.TutorPromptGuardService.HttpClientName),
    sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<QuizApi.Services.AiResilienceOptions>()));
builder.Services.AddScoped<QuizApi.Services.Tutor.TutorSecurityGuard>();
builder.Services.AddScoped<QuizApi.Services.Tutor.TutorConversationService>();
builder.Services.AddScoped<QuizApi.Services.Tutor.TutorTurnExecutor>();
builder.Services.AddHostedService<QuizApi.Services.ExpiredExamSessionWorker>();
builder.Services.AddScoped<QuizApi.Services.ExamAssistant.BankInventoryService>();
builder.Services.AddScoped<QuizApi.Services.ExamAssistant.BankQuestionSelector>();
builder.Services.AddScoped<QuizApi.Services.ExamAssistant.ExamIntentRouter>();
builder.Services.AddScoped<QuizApi.Services.ExamAssistant.ExamDraftModifier>();
builder.Services.AddSingleton<QuizApi.Services.CloudinaryService>();

// In-memory FixedWindowRateLimiter cho deployment 1 backend instance hiện tại;
// nếu sau này mở rộng nhiều instance cần chuyển sang distributed rate limiter (ví dụ Redis).
builder.Services.AddRateLimiter(options =>
{
    ConfigureWrongQuestionsAskAiRateLimiter(options);
    ConfigureChatbotTutorRateLimiter(options);
    ConfigureAuthLoginRateLimiter(options);
    ConfigureAuthChangePasswordRateLimiter(options);
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
        var policyName = context.HttpContext.GetEndpoint()?.Metadata
            .GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;

        string payload;
        if (string.Equals(policyName, "AuthChangePasswordPolicy", StringComparison.Ordinal) ||
            (policyName == null && context.HttpContext.Request.Path.StartsWithSegments("/api/Auth/change-password", StringComparison.OrdinalIgnoreCase)))
        {
            payload = JsonSerializer.Serialize(new
            {
                code = "AUTH_CHANGE_PASSWORD_RATE_LIMIT",
                message = "Bạn đã thực hiện quá nhiều lần thử. Vui lòng thử lại sau."
            });
        }
        else if (string.Equals(policyName, "AuthLoginPolicy", StringComparison.Ordinal) ||
            (policyName == null && context.HttpContext.Request.Path.StartsWithSegments("/api/Auth/login", StringComparison.OrdinalIgnoreCase)))
        {
            payload = JsonSerializer.Serialize(new
            {
                message = "Bạn đã thử đăng nhập quá nhiều lần. Vui lòng thử lại sau ít phút.",
                code = "AUTH_RATE_LIMIT_EXCEEDED"
            });
        }
        else
        {
            payload = JsonSerializer.Serialize(new
            {
                message = "Bạn đã yêu cầu gia sư AI quá nhiều lần. Vui lòng thử lại sau ít phút.",
                code = "AI_RATE_LIMIT_EXCEEDED"
            });
        }

        await context.HttpContext.Response.WriteAsync(payload, context.HttpContext.RequestAborted);
    };
});

// Cho phép upload file tối đa 20MB
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 20 * 1024 * 1024; // 20 MB
});
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 20 * 1024 * 1024; // 20 MB
});

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseCors("QuizChatPolicy");

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

// Đảm bảo không bị chặn Iframe
app.Use(async (context, next) =>
{
    context.Response.Headers.Remove("X-Frame-Options");
    context.Response.Headers.Append("Content-Security-Policy", "frame-ancestors 'self' http://localhost:5173 http://localhost:5174");
    await next();
});

// Phục vụ file tĩnh (ảnh câu hỏi) từ wwwroot/
// Frontend truy cập qua: http://localhost:PORT/uploads/question-images/xxx.jpg
app.UseStaticFiles();

app.MapControllers();

using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<QuizDbContext>();
    try {
        context.Database.ExecuteSqlRaw(@"
            IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ChatMessages]') AND type in (N'U'))
            BEGIN
                CREATE TABLE [dbo].[ChatMessages] (
                    [MessageId] INT IDENTITY(1,1) NOT NULL,
                    [Username] NVARCHAR(MAX) NOT NULL,
                    [UserMessage] NVARCHAR(MAX) NOT NULL,
                    [AiResponse] NVARCHAR(MAX) NOT NULL,
                    [SentAt] DATETIME2 NOT NULL DEFAULT (GETDATE()),
                    [Metadata] NVARCHAR(MAX) NULL,
                    CONSTRAINT [PK_ChatMessages] PRIMARY KEY CLUSTERED ([MessageId] ASC)
                );
            END
        ");

        context.Database.ExecuteSqlRaw(@"
            IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[Notifications]') AND type in (N'U'))
            BEGIN
                CREATE TABLE [dbo].[Notifications] (
                    [NotificationId] INT IDENTITY(1,1) NOT NULL,
                    [Title] NVARCHAR(MAX) NOT NULL,
                    [Message] NVARCHAR(MAX) NOT NULL,
                    [Type] NVARCHAR(50) NOT NULL DEFAULT ('Exam'),
                    [TargetId] INT NULL,
                    [IsRead] BIT NOT NULL DEFAULT (0),
                    [CreatedAt] DATETIME2 NOT NULL DEFAULT (GETDATE()),
                    [UserId] INT NULL,
                    CONSTRAINT [PK_Notifications] PRIMARY KEY CLUSTERED ([NotificationId] ASC)
                );
            END
        ");

        context.Database.ExecuteSqlRaw(@"
            IF EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[Notifications]') AND type in (N'U'))
            BEGIN
                IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[Notifications]') AND name = 'UserId')
                BEGIN
                    ALTER TABLE [dbo].[Notifications] ADD [UserId] INT NULL;
                END
                IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[Notifications]') AND name = 'Type')
                BEGIN
                    ALTER TABLE [dbo].[Notifications] ADD [Type] NVARCHAR(50) NOT NULL DEFAULT ('Exam');
                END
                IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[Notifications]') AND name = 'TargetId')
                BEGIN
                    ALTER TABLE [dbo].[Notifications] ADD [TargetId] INT NULL;
                END
            END
        ");
        context.Database.ExecuteSqlRaw(@"
            IF EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[QuestionBank]') AND type in (N'U'))
            BEGIN
                IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[QuestionBank]') AND name = 'ImageUrl')
                BEGIN
                    ALTER TABLE [dbo].[QuestionBank] ADD [ImageUrl] NVARCHAR(500) NULL;
                END
            END
        ");

        context.Database.ExecuteSqlRaw(@"
            IF EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ExamResults]') AND type in (N'U'))
            BEGIN
                IF NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[ExamResults]') AND name = 'ExitCount')
                BEGIN
                    EXEC sys.sp_executesql N'ALTER TABLE [dbo].[ExamResults] ADD [ExitCount] INT NOT NULL CONSTRAINT [DF_ExamResults_ExitCount] DEFAULT ((0));';
                END
            END
        ");

        context.Database.ExecuteSqlRaw(@"
            IF EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[ExamResults]') AND type in (N'U'))
               AND EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID(N'[dbo].[ExamResults]') AND name = 'ExitCount')
               AND NOT EXISTS (SELECT * FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'[dbo].[ExamResults]') AND name = N'CK_ExamResults_ExitCount')
            BEGIN
                EXEC sys.sp_executesql N'ALTER TABLE [dbo].[ExamResults] ADD CONSTRAINT [CK_ExamResults_ExitCount] CHECK ([ExitCount] >= 0);';
            END
        ");

        context.Database.ExecuteSqlRaw(@"
            IF NOT EXISTS (SELECT * FROM sys.objects WHERE object_id = OBJECT_ID(N'[dbo].[RevokedTokens]') AND type in (N'U'))
            BEGIN
                CREATE TABLE [dbo].[RevokedTokens] (
                    [Id] INT IDENTITY(1,1) NOT NULL,
                    [Jti] NVARCHAR(128) NOT NULL,
                    [UserId] INT NULL,
                    [RevokedAtUtc] DATETIME2 NOT NULL CONSTRAINT [DF_RevokedTokens_RevokedAtUtc] DEFAULT (SYSUTCDATETIME()),
                    [ExpiresAtUtc] DATETIME2 NOT NULL,
                    CONSTRAINT [PK_RevokedTokens] PRIMARY KEY CLUSTERED ([Id] ASC)
                );
            END
            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'[dbo].[RevokedTokens]') AND name = N'UQ_RevokedTokens_Jti'
            )
            BEGIN
                CREATE UNIQUE NONCLUSTERED INDEX [UQ_RevokedTokens_Jti]
                    ON [dbo].[RevokedTokens] ([Jti] ASC);
            END
            IF NOT EXISTS (
                SELECT 1 FROM sys.indexes
                WHERE object_id = OBJECT_ID(N'[dbo].[RevokedTokens]') AND name = N'IX_RevokedTokens_ExpiresAtUtc'
            )
            BEGIN
                CREATE NONCLUSTERED INDEX [IX_RevokedTokens_ExpiresAtUtc]
                    ON [dbo].[RevokedTokens] ([ExpiresAtUtc] ASC);
            END
        ");

        context.Database.ExecuteSqlRaw(@"
            IF OBJECT_ID(N'dbo.Users', N'U') IS NOT NULL
            BEGIN
                IF OBJECT_ID(N'dbo.WrongQuestionProgress', N'U') IS NULL
                BEGIN
                    CREATE TABLE [dbo].[WrongQuestionProgress] (
                        [ProgressId]         INT IDENTITY(1,1) NOT NULL,
                        [UserId]             INT NOT NULL,
                        [QuestionId]         INT NOT NULL,
                        [IsMastered]         BIT NOT NULL CONSTRAINT [DF_WrongQuestionProgress_IsMastered] DEFAULT ((0)),
                        [IsDismissed]        BIT NOT NULL CONSTRAINT [DF_WrongQuestionProgress_IsDismissed] DEFAULT ((0)),
                        [LastMissedResultId] INT NULL,
                        [LastMissedAt]       DATETIME2 NULL,
                        [MasteredAt]         DATETIME2 NULL,
                        [DismissedAt]        DATETIME2 NULL,
                        [LastAttemptAt]      DATETIME2 NULL,
                        [AttemptCount]       INT NOT NULL CONSTRAINT [DF_WrongQuestionProgress_AttemptCount] DEFAULT ((0)),

                        CONSTRAINT [PK_WrongQuestionProgress] PRIMARY KEY CLUSTERED ([ProgressId] ASC),
                        CONSTRAINT [FK_WrongQuestionProgress_Users_UserId]
                            FOREIGN KEY ([UserId]) REFERENCES [dbo].[Users]([UserId]) ON DELETE NO ACTION,
                        CONSTRAINT [CK_WrongQuestionProgress_AttemptCount]
                            CHECK ([AttemptCount] >= (0)),
                        CONSTRAINT [CK_WrongQuestionProgress_DismissRequiresMastered]
                            CHECK ([IsDismissed] = (0) OR [IsMastered] = (1))
                    );
                END
                ELSE
                BEGIN
                    DECLARE @ExpectedWqpCols TABLE (
                        ColName    SYSNAME NOT NULL,
                        DataType   SYSNAME NOT NULL,
                        MaxLen     SMALLINT NOT NULL,
                        PrecVal    TINYINT NOT NULL,
                        ScaleVal   TINYINT NOT NULL,
                        IsNullable BIT NOT NULL,
                        IsIdentity BIT NOT NULL
                    );

                    INSERT INTO @ExpectedWqpCols (ColName, DataType, MaxLen, PrecVal, ScaleVal, IsNullable, IsIdentity)
                    VALUES
                        (N'ProgressId',         N'int',       4, 10, 0, 0, 1),
                        (N'UserId',             N'int',       4, 10, 0, 0, 0),
                        (N'QuestionId',         N'int',       4, 10, 0, 0, 0),
                        (N'IsMastered',         N'bit',       1,  1, 0, 0, 0),
                        (N'IsDismissed',        N'bit',       1,  1, 0, 0, 0),
                        (N'LastMissedResultId', N'int',       4, 10, 0, 1, 0),
                        (N'LastMissedAt',       N'datetime2', 8, 27, 7, 1, 0),
                        (N'MasteredAt',         N'datetime2', 8, 27, 7, 1, 0),
                        (N'DismissedAt',        N'datetime2', 8, 27, 7, 1, 0),
                        (N'LastAttemptAt',      N'datetime2', 8, 27, 7, 1, 0),
                        (N'AttemptCount',       N'int',       4, 10, 0, 0, 0);

                    IF EXISTS (
                        SELECT 1
                        FROM @ExpectedWqpCols e
                        LEFT JOIN sys.columns c
                            ON c.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
                           AND c.name = e.ColName
                        WHERE c.column_id IS NULL
                           OR TYPE_NAME(c.user_type_id) <> e.DataType
                           OR c.max_length <> e.MaxLen
                           OR c.precision <> e.PrecVal
                           OR c.scale <> e.ScaleVal
                           OR c.is_nullable <> e.IsNullable
                           OR c.is_identity <> e.IsIdentity
                    )
                        RAISERROR(N'[Database Init] Bang dbo.WrongQuestionProgress sai cau truc cot/kieu du lieu/nullability/identity.', 16, 1);

                    IF NOT EXISTS (
                        SELECT 1 FROM sys.columns c
                        JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
                        WHERE c.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress') AND c.name = N'IsMastered'
                          AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'0'
                    )
                        RAISERROR(N'[Database Init] Cot WrongQuestionProgress.IsMastered thieu hoac sai DEFAULT 0.', 16, 1);

                    IF NOT EXISTS (
                        SELECT 1 FROM sys.columns c
                        JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
                        WHERE c.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress') AND c.name = N'IsDismissed'
                          AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'0'
                    )
                        RAISERROR(N'[Database Init] Cot WrongQuestionProgress.IsDismissed thieu hoac sai DEFAULT 0.', 16, 1);

                    IF NOT EXISTS (
                        SELECT 1 FROM sys.columns c
                        JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
                        WHERE c.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress') AND c.name = N'AttemptCount'
                          AND REPLACE(REPLACE(REPLACE(dc.definition, N' ', N''), N'(', N''), N')', N'') = N'0'
                    )
                        RAISERROR(N'[Database Init] Cot WrongQuestionProgress.AttemptCount thieu hoac sai DEFAULT 0.', 16, 1);

                    IF NOT EXISTS (
                        SELECT 1
                        FROM sys.key_constraints kc
                        JOIN sys.indexes i ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
                        WHERE kc.parent_object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
                          AND kc.type = 'PK' AND kc.name = N'PK_WrongQuestionProgress' AND i.type = 1 AND i.is_disabled = 0
                          AND (
                              SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                              FROM sys.index_columns ic
                              JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
                              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
                          ) = N'ProgressId'
                    )
                        RAISERROR(N'[Database Init] Primary Key PK_WrongQuestionProgress sai cau truc.', 16, 1);

                    IF NOT EXISTS (
                        SELECT 1
                        FROM sys.foreign_keys fk
                        JOIN sys.foreign_key_columns fkc ON fk.object_id = fkc.constraint_object_id
                        JOIN sys.columns c1 ON fkc.parent_object_id = c1.object_id AND fkc.parent_column_id = c1.column_id
                        JOIN sys.columns c2 ON fkc.referenced_object_id = c2.object_id AND fkc.referenced_column_id = c2.column_id
                        WHERE fk.parent_object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
                          AND fk.name = N'FK_WrongQuestionProgress_Users_UserId'
                          AND fk.referenced_object_id = OBJECT_ID(N'dbo.Users')
                          AND fk.delete_referential_action = 0 AND fk.is_disabled = 0 AND fk.is_not_trusted = 0
                          AND c1.name = N'UserId' AND c2.name = N'UserId'
                          AND (SELECT COUNT(*) FROM sys.foreign_key_columns fkc2 WHERE fkc2.constraint_object_id = fk.object_id) = 1
                    )
                        RAISERROR(N'[Database Init] Foreign Key FK_WrongQuestionProgress_Users_UserId sai cau truc.', 16, 1);

                    IF NOT EXISTS (
                        SELECT 1 FROM sys.check_constraints cc
                        WHERE cc.parent_object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
                          AND cc.name = N'CK_WrongQuestionProgress_AttemptCount' AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
                          AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') = N'[AttemptCount]>=0'
                    )
                        RAISERROR(N'[Database Init] Check constraint CK_WrongQuestionProgress_AttemptCount sai cau truc.', 16, 1);

                    IF NOT EXISTS (
                        SELECT 1 FROM sys.check_constraints cc
                        WHERE cc.parent_object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
                          AND cc.name = N'CK_WrongQuestionProgress_DismissRequiresMastered' AND cc.is_disabled = 0 AND cc.is_not_trusted = 0
                          AND REPLACE(REPLACE(REPLACE(cc.definition, N' ', N''), N'(', N''), N')', N'') IN (
                              N'[IsDismissed]=0OR[IsMastered]=1',
                              N'[IsMastered]=1OR[IsDismissed]=0'
                          )
                    )
                        RAISERROR(N'[Database Init] Check constraint CK_WrongQuestionProgress_DismissRequiresMastered sai cau truc.', 16, 1);
                END

                IF NOT EXISTS (
                    SELECT 1 FROM sys.indexes
                    WHERE object_id = OBJECT_ID(N'dbo.WrongQuestionProgress') AND name = N'UQ_WrongQuestionProgress_User_Question'
                )
                BEGIN
                    EXEC sys.sp_executesql N'
                        CREATE UNIQUE NONCLUSTERED INDEX [UQ_WrongQuestionProgress_User_Question]
                            ON [dbo].[WrongQuestionProgress] ([UserId] ASC, [QuestionId] ASC);
                    ';
                END
                ELSE IF NOT EXISTS (
                    SELECT 1 FROM sys.indexes i
                    WHERE i.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
                      AND i.name = N'UQ_WrongQuestionProgress_User_Question'
                      AND i.type = 2 AND i.is_unique = 1 AND i.is_disabled = 0 AND i.has_filter = 0
                      AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic_inc WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1)
                      AND (
                          SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                          FROM sys.index_columns ic
                          JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
                          WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
                      ) = N'UserId,QuestionId'
                )
                    RAISERROR(N'[Database Init] Index UQ_WrongQuestionProgress_User_Question sai cau truc.', 16, 1);

                IF NOT EXISTS (
                    SELECT 1 FROM sys.indexes
                    WHERE object_id = OBJECT_ID(N'dbo.WrongQuestionProgress') AND name = N'IX_WrongQuestionProgress_User_Mastered_Dismissed'
                )
                BEGIN
                    EXEC sys.sp_executesql N'
                        CREATE NONCLUSTERED INDEX [IX_WrongQuestionProgress_User_Mastered_Dismissed]
                            ON [dbo].[WrongQuestionProgress] ([UserId] ASC, [IsMastered] ASC, [IsDismissed] ASC);
                    ';
                END
                ELSE IF NOT EXISTS (
                    SELECT 1 FROM sys.indexes i
                    WHERE i.object_id = OBJECT_ID(N'dbo.WrongQuestionProgress')
                      AND i.name = N'IX_WrongQuestionProgress_User_Mastered_Dismissed'
                      AND i.type = 2 AND i.is_unique = 0 AND i.is_disabled = 0 AND i.has_filter = 0
                      AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic_inc WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1)
                      AND (
                          SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                          FROM sys.index_columns ic
                          JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
                          WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
                      ) = N'UserId,IsMastered,IsDismissed'
                )
                    RAISERROR(N'[Database Init] Index IX_WrongQuestionProgress_User_Mastered_Dismissed sai cau truc.', 16, 1);

                IF OBJECT_ID(N'dbo.Users', N'U') IS NOT NULL
                   AND NOT EXISTS (
                       SELECT 1 FROM sys.indexes i
                       WHERE i.object_id = OBJECT_ID(N'dbo.Users')
                         AND i.is_unique = 1 AND i.is_disabled = 0 AND i.has_filter = 0
                         AND NOT EXISTS (SELECT 1 FROM sys.index_columns ic_inc WHERE ic_inc.object_id = i.object_id AND ic_inc.index_id = i.index_id AND ic_inc.is_included_column = 1)
                         AND (
                             SELECT STRING_AGG(col.name, N',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                             FROM sys.index_columns ic
                             JOIN sys.columns col ON ic.object_id = col.object_id AND ic.column_id = col.column_id
                             WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
                         ) = N'Username'
                   )
                BEGIN
                    DECLARE @DupUsernameCnt INT = 0;
                    SELECT @DupUsernameCnt = COUNT(*) FROM (
                        SELECT LOWER([Username]) AS NormUsername
                        FROM [dbo].[Users]
                        GROUP BY LOWER([Username])
                        HAVING COUNT(*) > 1
                    ) d;
                    IF @DupUsernameCnt > 0
                        RAISERROR(N'[Database Init] dbo.Users co Username trung lap (khong phan biet hoa thuong), khong the tao UQ_Users_Username.', 16, 1);

                    CREATE UNIQUE NONCLUSTERED INDEX [UQ_Users_Username]
                        ON [dbo].[Users] ([Username] ASC);
                END
            END
        ");
    } catch (Exception ex) {
        Console.WriteLine($"[Database Init] Error creating or altering database tables: {ex.Message}");
        if (ex.Message.Contains("WrongQuestionProgress", StringComparison.OrdinalIgnoreCase))
        {
            throw;
        }
    }
}

app.Run();

public partial class Program
{
    public static void ConfigureJwtTokenValidationEvents(JwtBearerOptions options)
    {
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var revocationService = context.HttpContext.RequestServices
                    .GetService<QuizApi.Services.ITokenRevocationService>();
                if (revocationService == null)
                {
                    return;
                }

                var authHeader = context.Request.Headers.Authorization.ToString();
                var tokenId = QuizApi.Services.TokenIdentifierHelper.ExtractTokenId(
                    context.Principal,
                    authHeader,
                    context.SecurityToken);

                if (string.IsNullOrWhiteSpace(tokenId))
                {
                    return;
                }

                var isRevoked = await revocationService.IsTokenRevokedAsync(
                    tokenId,
                    context.HttpContext.RequestAborted);

                if (isRevoked)
                {
                    context.HttpContext.Items["AuthFailureReason"] = "TOKEN_REVOKED";
                    context.Fail("Token has been revoked.");
                }
            },
            OnChallenge = async context =>
            {
                if (context.HttpContext.Items.TryGetValue("AuthFailureReason", out var reason) &&
                    string.Equals(reason as string, "TOKEN_REVOKED", StringComparison.Ordinal))
                {
                    context.HandleResponse();
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.ContentType = "application/json; charset=utf-8";
                    var payload = JsonSerializer.Serialize(new
                    {
                        code = "TOKEN_REVOKED",
                        message = "Phiên đăng nhập đã hết hiệu lực. Vui lòng đăng nhập lại."
                    });
                    await context.Response.WriteAsync(payload, context.HttpContext.RequestAborted);
                }
            }
        };
    }

    public static void ConfigureWrongQuestionsAskAiRateLimiter(RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        options.AddPolicy("WrongQuestionsAskAiPolicy", httpContext =>
        {
            var userIdClaim = httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!int.TryParse(userIdClaim, out var uid) || uid <= 0)
            {
                return RateLimitPartition.GetNoLimiter("unauthenticated");
            }

            return RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: $"user:{uid}",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 5,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
        });

        options.OnRejected = async (context, cancellationToken) =>
        {
            context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
            var payload = JsonSerializer.Serialize(new
            {
                message = "Bạn đã yêu cầu gia sư AI quá nhiều lần. Vui lòng thử lại sau ít phút.",
                code = "AI_RATE_LIMIT_EXCEEDED"
            });
            await context.HttpContext.Response.WriteAsync(payload, context.HttpContext.RequestAborted);
        };
    }

    public static void ConfigureChatbotTutorRateLimiter(RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        options.AddPolicy("ChatbotTutorPolicy", httpContext =>
        {
            var userIdClaim = httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (int.TryParse(userIdClaim, out var uid) && uid > 0)
            {
                return RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: $"tutor:user:{uid}",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 15,
                        Window = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    });
            }

            var username = httpContext.User.Identity?.Name;
            var partitionKey = !string.IsNullOrWhiteSpace(username)
                ? $"tutor:name:{username}"
                : $"tutor:ip:{httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

            return RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: partitionKey,
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 15,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
        });
    }

    public static void ConfigureAuthLoginRateLimiter(RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        options.AddPolicy("AuthLoginPolicy", httpContext =>
        {
            var clientIp = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            return RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: $"login:{clientIp}",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
        });

        options.OnRejected = async (context, cancellationToken) =>
        {
            context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
            var payload = JsonSerializer.Serialize(new
            {
                message = "Bạn đã thử đăng nhập quá nhiều lần. Vui lòng thử lại sau ít phút.",
                code = "AUTH_RATE_LIMIT_EXCEEDED"
            });
            await context.HttpContext.Response.WriteAsync(payload, context.HttpContext.RequestAborted);
        };
    }

    public static void ConfigureAuthChangePasswordRateLimiter(RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        options.AddPolicy("AuthChangePasswordPolicy", httpContext =>
        {
            var userIdClaim = httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!int.TryParse(userIdClaim, out var uid) || uid <= 0)
            {
                return RateLimitPartition.GetNoLimiter("invalid-claim");
            }

            return RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: $"changepwd:user:{uid}",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 5,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
        });

        options.OnRejected = async (context, cancellationToken) =>
        {
            context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
            var payload = JsonSerializer.Serialize(new
            {
                code = "AUTH_CHANGE_PASSWORD_RATE_LIMIT",
                message = "Bạn đã thực hiện quá nhiều lần thử. Vui lòng thử lại sau."
            });
            await context.HttpContext.Response.WriteAsync(payload, context.HttpContext.RequestAborted);
        };
    }
}
