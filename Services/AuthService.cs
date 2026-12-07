
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;

using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;

using MongoDB.Driver;

using ShopSphere.Api.Data;
using ShopSphere.Api.DTOs.Auth;
using ShopSphere.Api.Models;

namespace ShopSphere.Api.Services;

public class AuthService
{
    private readonly IMongoCollection<User> _users;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly IConfiguration _configuration;

    public AuthService(
        MongoDbContext context,
        IPasswordHasher<User> passwordHasher,
        IConfiguration configuration)
    {
        _users = context.Database.GetCollection<User>("Users");
        _passwordHasher = passwordHasher;
        _configuration = configuration;
    }

    public async Task EnsureIndexesAsync()
    {
        var index = new CreateIndexModel<User>(
            Builders<User>.IndexKeys
                .Ascending(user => user.NormalizedEmail),
            new CreateIndexOptions
            {
                Unique = true,
                Name = "ux_users_normalized_email"
            });

        await _users.Indexes.CreateOneAsync(index);
    }

    public async Task<AuthResponse?> RegisterAsync(
        RegisterRequest request)
    {
        var email = NormalizeEmail(request.Email);

        var existingUser = await _users
            .Find(user => user.NormalizedEmail == email)
            .FirstOrDefaultAsync();

        if (existingUser is not null)
        {
            return null;
        }

        var user = new User
        {
            DisplayName = request.DisplayName.Trim(),
            Email = request.Email.Trim(),
            NormalizedEmail = email,
            Role = "Customer",
            IsActive = true,
            CreatedAtUtc = DateTime.UtcNow
        };

        user.PasswordHash = _passwordHasher.HashPassword(
            user,
            request.Password
        );

        try
        {
            await _users.InsertOneAsync(user);
        }
        catch (MongoWriteException ex)
            when (ex.WriteError?.Category ==
                  ServerErrorCategory.DuplicateKey)
        {
            return null;
        }

        return GenerateToken(user);
    }

    public async Task<AuthResponse?> LoginAsync(
        LoginRequest request)
    {
        var email = NormalizeEmail(request.Email);

        var user = await _users
            .Find(item => item.NormalizedEmail == email)
            .FirstOrDefaultAsync();

        if (user is null || !user.IsActive)
        {
            return null;
        }

        var verificationResult =
            _passwordHasher.VerifyHashedPassword(
                user,
                user.PasswordHash,
                request.Password
            );

        if (verificationResult == PasswordVerificationResult.Failed)
        {
            return null;
        }

        if (verificationResult ==
            PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash =
                _passwordHasher.HashPassword(user, request.Password);

            await _users.ReplaceOneAsync(
                item => item.Id == user.Id,
                user
            );
        }

        return GenerateToken(user);
    }

    private AuthResponse GenerateToken(User user)
    {
        var secret = _configuration["Jwt:Secret"]
            ?? throw new InvalidOperationException(
                "JWT secret is missing.");

        var issuer = _configuration["Jwt:Issuer"]
            ?? throw new InvalidOperationException(
                "JWT issuer is missing.");

        var audience = _configuration["Jwt:Audience"]
            ?? throw new InvalidOperationException(
                "JWT audience is missing.");

        var keyBytes = Encoding.UTF8.GetBytes(secret);

        if (keyBytes.Length < 32)
        {
            throw new InvalidOperationException(
                "JWT secret must contain at least 32 bytes.");
        }

        var key = new SymmetricSecurityKey(keyBytes);

        var credentials = new SigningCredentials(
            key,
            SecurityAlgorithms.HmacSha256
        );

        var expiresAt = DateTime.UtcNow.AddMinutes(30);

        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id!),
            new Claim(ClaimTypes.NameIdentifier, user.Id!),
            new Claim(ClaimTypes.Name, user.DisplayName),
            new Claim(ClaimTypes.Email, user.Email),
            new Claim(ClaimTypes.Role, user.Role),
            new Claim(JwtRegisteredClaimNames.Jti,
                Guid.NewGuid().ToString())
        };

        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            expires: expiresAt,
            signingCredentials: credentials
        );

        return new AuthResponse
        {
            AccessToken = new JwtSecurityTokenHandler()
                .WriteToken(token),
            UserId = user.Id!,
            DisplayName = user.DisplayName,
            Email = user.Email,
            Role = user.Role,
            ExpiresAtUtc = expiresAt
        };
    }

    private static string NormalizeEmail(string email)
    {
        return email.Trim().ToUpperInvariant();
    }
}
