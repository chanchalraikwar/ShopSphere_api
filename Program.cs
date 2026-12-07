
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

// Controllers
builder.Services.AddControllers();

// MongoDB
builder.Services.AddSingleton<MongoDbContext>();
builder.Services.AddScoped<MongoDbInitializer>();

// Application Services
builder.Services.AddScoped<ProductService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<OrderService>();
builder.Services.AddScoped<PaymentService>();

builder.Services.AddSingleton<RedisService>();

// Stripe Configuration
var stripeSecretKey =
    builder.Configuration["Stripe:SecretKey"];

if (string.IsNullOrWhiteSpace(stripeSecretKey))
{
    throw new InvalidOperationException(
        "Stripe:SecretKey is missing. Configure it using .NET User Secrets.");
}

if (!stripeSecretKey.StartsWith(
        "sk_test_",
        StringComparison.Ordinal) &&
    !stripeSecretKey.StartsWith(
        "sk_live_",
        StringComparison.Ordinal))
{
    throw new InvalidOperationException(
        "Invalid Stripe key. The backend requires a secret key beginning with sk_test_ or sk_live_. Never use a publishable pk_ key.");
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
var jwtSecret = builder.Configuration["Jwt:Secret"]
    ?? throw new InvalidOperationException(
        "JWT secret is missing. Configure Jwt:Secret.");

var jwtIssuer = builder.Configuration["Jwt:Issuer"]
    ?? throw new InvalidOperationException(
        "JWT issuer is missing.");

var jwtAudience = builder.Configuration["Jwt:Audience"]
    ?? throw new InvalidOperationException(
        "JWT audience is missing.");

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

// CORS
builder.Services.AddCors(options =>
{
    options.AddPolicy("AngularPolicy", policy =>
    {
        policy
            .WithOrigins("http://localhost:4200")
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

// Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Build Application
var app = builder.Build();

// Middleware Pipeline
app.UseExceptionHandler();

// Explicitly configure wwwroot for uploaded images.
var webRootPath = Path.Combine(
    app.Environment.ContentRootPath,
    "wwwroot");

Directory.CreateDirectory(webRootPath);

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(webRootPath)
});

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseRouting();

app.UseCors("AngularPolicy");

app.UseMiddleware<RedisRateLimitingMiddleware>();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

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
