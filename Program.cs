using System.Text;
using System.Text.Json.Serialization;
using EdgeTech.API.Data;
using EdgeTech.API.Models;
using EdgeTech.API.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Conventions;

// 1. Configure MongoDB Global Conventions & ClassMaps before any Mongo operations
var conventionPack = new ConventionPack
{
    new IgnoreExtraElementsConvention(true),
    new IgnoreIfNullConvention(true)
};
ConventionRegistry.Register("GlobalConventions", conventionPack, t => true);

foreach (var type in typeof(Order).Assembly.GetTypes().Where(t => t.Namespace == "EdgeTech.API.Models" && t.IsClass))
{
    if (!BsonClassMap.IsClassMapRegistered(type))
    {
        var classMap = new BsonClassMap(type);
        classMap.AutoMap();
        classMap.SetIgnoreExtraElements(true);
        BsonClassMap.RegisterClassMap(classMap);
    }
}

var builder = WebApplication.CreateBuilder(args);

// Mongo
builder.Services.AddSingleton<MongoDbContext>();

// JWT
// This key is in source control, so anyone who has seen the code can sign admin tokens with it. Development only.
const string developmentJwtSecret = "DevelopmentJwtSecretKey1234567890!";
var jwtSecret = builder.Configuration["Jwt:Secret"];
if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Contains("SET_IN_ENVIRONMENT", StringComparison.OrdinalIgnoreCase))
    jwtSecret = Environment.GetEnvironmentVariable("JWT_SECRET");
if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret == developmentJwtSecret)
{
    if (!builder.Environment.IsDevelopment())
        throw new InvalidOperationException("Set Jwt__Secret (or JWT_SECRET) to a private random value of at least 32 characters. The development key is not allowed outside Development.");
    jwtSecret = developmentJwtSecret;
}
builder.Configuration["Jwt:Secret"] = jwtSecret; // JwtService signs with the same key that is validated below

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = builder.Configuration["Jwt:Issuer"] ?? "EdgeTechAPI",
        ValidAudience = builder.Configuration["Jwt:Audience"] ?? "EdgeTechClient",
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret))
    };
});

builder.Services.AddAuthorization();

// Services
builder.Services.AddScoped<IJwtService, JwtService>();
builder.Services.AddScoped<IBlobStorageService, BlobStorageService>();
builder.Services.AddScoped<IIdGeneratorService, IdGeneratorService>();
builder.Services.AddScoped<OrderLinesService>();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Per visitor. High enough for several buyers behind one mobile network address.
    options.AddPolicy("leads", context => System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
        context.Request.Headers["X-Forwarded-For"].FirstOrDefault()?.Split(',')[0].Trim() ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.Configure<MetaOptions>(builder.Configuration.GetSection("Meta"));
builder.Services.AddHttpClient<IMetaConversionsService, MetaConversionsService>();
builder.Services.AddSingleton<IMetaConversionQueue, MetaConversionQueue>();
builder.Services.Configure<DeliveryOptions>(builder.Configuration.GetSection("Delivery"));
builder.Services.Configure<SslCommerzOptions>(builder.Configuration.GetSection("SslCommerz"));
builder.Services.AddHttpClient<SslCommerzService>(c => c.Timeout = TimeSpan.FromSeconds(30));

// CORS
var configuredOrigins = (builder.Configuration["Frontend:Url"] ?? "http://localhost:3000,http://localhost:3001,https://edgetech.com.bd,https://www.edgetech.com.bd")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.SetIsOriginAllowed(origin =>
        {
            if (string.IsNullOrWhiteSpace(origin)) return false;
            try
            {
                var uri = new Uri(origin);
                return uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                       uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                       uri.Host.Equals("edgetech.com.bd", StringComparison.OrdinalIgnoreCase) ||
                       uri.Host.EndsWith(".edgetech.com.bd", StringComparison.OrdinalIgnoreCase) ||
                       uri.Host.EndsWith(".vercel.app", StringComparison.OrdinalIgnoreCase) ||
                       configuredOrigins.Any(o => o.TrimEnd('/').Equals(origin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return false;
            }
        })
        .AllowAnyMethod()
        .AllowAnyHeader()
        .AllowCredentials();
    });
});

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "EdgeTech API",
        Version = "v1",
        Description = "REST API for EdgeTech ecommerce workflows: auth, catalog, cart, orders, package builder, and admin operations."
    });
    c.SupportNonNullableReferenceTypes();
    c.UseInlineDefinitionsForEnums();

    var xmlFile = $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
    {
        c.IncludeXmlComments(xmlPath, includeControllerXmlComments: true);
    }

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        In = ParameterLocation.Header,
        Description = "JWT Authorization header using the Bearer scheme. Example: 'Bearer {token}'",
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        BearerFormat = "JWT",
        Scheme = "bearer"
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

// Initialize Mongo collections/indexes/seed on startup without crashing the API when the database is unavailable.
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<MongoDbContext>();
    try
    {
        await MongoDbInitializer.InitializeAsync(db, builder.Configuration["Admin:InitialPassword"], app.Logger);
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "MongoDB initialization skipped because the database is unavailable or not configured. Swagger and app startup will continue in degraded mode.");
    }
}

app.UseSwagger();
app.UseSwaggerUI();

// Behind reverse proxies like Cloudflare, SSL is terminated at the edge.
// app.UseHttpsRedirection() is omitted to prevent 301 redirect loops.
app.UseCors("AllowFrontend");
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();

app.Run();
