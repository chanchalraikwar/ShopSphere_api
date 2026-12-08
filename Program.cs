
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.FileProviders;
using Microsoft.IdentityModel.Tokens;
using ShopSphere.Api.Errors;
using ShopSphere.Api.Middleware;
using ShopSphere.Api.Data;
using ShopSphere.Api.Models;
using ShopSphere.Api.Services;

using StripeClient = Stripe.StripeClient;
using IStripeClient = Stripe.IStripeClient;

var builder = WebApplication.CreateBuilder(args);

// Environment variables are loaded automatically.
 
/// Controllers
builder.Services.AddControllers();

// MongoDB
builder.Services.AddSingleton<MongoDbContext>();
builder.Services.AddScoped<MongoDbInitializer>();

// Application Services
builder.Services.AddScoped<ProductService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<OrderService>();
builder.Services.AddScoped<PaymentService>();

// Redis
builder.Services.AddSingleton<RedisService>();

// Stripe Configuration
var stripeSecretKey =
    builder.Configuration["Stripe:SecretKey"];

if (string.IsNullOrWhiteSpace(stripeSecretKey))
{
    throw new InvalidOperationException(
        "Stripe:SecretKey is missing. " +
        "Configure Stripe__SecretKey in environment variables.");
}

if (!stripeSecretKey.StartsWith(
        "sk_test_",
        StringComparison.Ordinal) &&
    !stripeSecretKey.StartsWith(
        "sk_live_",
        StringComparison.Ordinal))
{
    throw new InvalidOperationException(
        "Invalid Stripe secret key. " +
        "The backend requires a key beginning with sk_test_ or sk_live_.");
}

builder.Services.AddSingleton<IStripeClient>(
    _ => new StripeClient(stripeSecretKey));

// Exception Handling
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GlobalExceptionHandler>();

// Password Hashing
builder.Services.AddScoped<
    IPasswordHasher<User>,
    PasswordHasher<User>>();

// JWT Authentication
var jwtSecret =
    builder.Configuration["Jwt:Secret"];

var jwtIssuer =
    builder.Configuration["Jwt:Issuer"];

var jwtAudience =
    builder.Configuration["Jwt:Audience"];

if (string.IsNullOrWhiteSpace(jwtSecret))
{
    throw new InvalidOperationException(
        "JWT secret is missing. Configure Jwt__Secret.");
}

if (string.IsNullOrWhiteSpace(jwtIssuer))
{
    throw new InvalidOperationException(
        "JWT issuer is missing. Configure Jwt__Issuer.");
}

if (string.IsNullOrWhiteSpace(jwtAudience))
{
    throw new InvalidOperationException(
        "JWT audience is missing. Configure Jwt__Audience.");
}

var keyBytes = Encoding.UTF8.GetBytes(jwtSecret);

if (keyBytes.Length < 32)
{
    throw new InvalidOperationException(
        "JWT secret must contain at least 32 bytes.");
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters =
            new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = jwtIssuer,

                ValidateAudience = true,
                ValidAudience = jwtAudience,

                ValidateIssuerSigningKey = true,
                IssuerSigningKey =
                    new SymmetricSecurityKey(keyBytes),

                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(30),

                NameClaimType =
                    System.Security.Claims.ClaimTypes.Name,

                RoleClaimType =
                    System.Security.Claims.ClaimTypes.Role
            };
    });

builder.Services.AddAuthorization();

// CORS Configuration
// Supports Vercel deployment and local Angular development.
var allowedOrigins = builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>();

if (allowedOrigins == null || allowedOrigins.Length == 0)
{
    allowedOrigins = new[]
    {
        "http://localhost:4200",
        "https://shop-sphere-ui-git-main-chanchal7.vercel.app"
    };
}

builder.Services.AddCors(options =>
{
    options.AddPolicy("AngularPolicy", policy =>
    {
        policy
            .WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

// Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Build Application
var app = builder.Build();

// Exception Handling
app.UseExceptionHandler();

// Configure wwwroot for uploaded images
var webRootPath = Path.Combine(
    app.Environment.ContentRootPath,
    "wwwroot");

Directory.CreateDirectory(webRootPath);

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(webRootPath)
});

// Swagger
// Development only
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Routing
app.UseRouting();

// CORS must run before middleware that may short-circuit requests.
app.UseCors("AngularPolicy");

// Redis Rate Limiting
app.UseMiddleware<RedisRateLimitingMiddleware>();

// Authentication and Authorization
app.UseAuthentication();
app.UseAuthorization();

// Controllers
app.MapControllers();

// Root API endpoint
app.MapGet("/", () => Results.Ok(new
{
    application = "ShopSphere API",
    status = "Running",
    message = "Welcome to ShopSphere API",
    documentation = "/swagger"
}));

// Initialize Database Indexes
using (var scope = app.Services.CreateScope())
{
    var authService =
        scope.ServiceProvider.GetRequiredService<AuthService>();

    var mongoDbInitializer =
        scope.ServiceProvider.GetRequiredService<MongoDbInitializer>();

    await authService.EnsureIndexesAsync();
    await mongoDbInitializer.EnsureIndexesAsync();
}

// Start Application
app.Run();
