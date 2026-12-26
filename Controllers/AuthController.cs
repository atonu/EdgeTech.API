using System.Security.Claims;
using EdgeTech.API.Data;
using EdgeTech.API.Models;
using EdgeTech.API.Models.DTOs;
using EdgeTech.API.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;

namespace EdgeTech.API.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
    private readonly MongoDbContext _db;
    private readonly PasswordHasher<ApplicationUser> _passwordHasher;
    private readonly IJwtService _jwt;

    public AuthController(MongoDbContext db, IJwtService jwt)
    {
        _db = db;
        _passwordHasher = new PasswordHasher<ApplicationUser>();
        _jwt = jwt;
    }

    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest req)
    {
        if (req == null || string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.Password))
            return BadRequest(new { message = "Email and password are required.", errors = new[] { "Email and password are required." } });

        var normalizedEmail = req.Email.Trim().ToLowerInvariant();
        if (normalizedEmail == "admin@edgetech.com")
            return BadRequest(new { message = "This account cannot be registered publicly.", errors = new[] { "This account cannot be registered publicly." } });

        var existing = await _db.Users.Find(u => u.Email == normalizedEmail).FirstOrDefaultAsync();
        if (existing != null)
            return BadRequest(new { message = "Email is already in use.", errors = new[] { "Email is already in use." } });

        var user = new ApplicationUser
        {
            UserName = normalizedEmail,
            Email = normalizedEmail,
            FirstName = (req.FirstName ?? "").Trim(),
            LastName = (req.LastName ?? "").Trim(),
            Phone = Clean(req.Phone, 20),
            District = Clean(req.District, 60),
            Address = Clean(req.Address, 300),
            Role = "User",
            EmailConfirmed = true
        };
        user.PasswordHash = _passwordHasher.HashPassword(user, req.Password);

        await _db.Users.InsertOneAsync(user);

        var roles = new List<string> { user.Role };
        var token = _jwt.GenerateAccessToken(user, roles);
        var refreshToken = _jwt.GenerateRefreshToken();

        return Ok(new AuthResponse(token, refreshToken, DateTime.UtcNow.AddHours(1),
            UserDto.From(user)));
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest req)
    {
        var normalizedEmail = req.Email.Trim().ToLowerInvariant();
        var user = await _db.Users.Find(u => u.Email == normalizedEmail).FirstOrDefaultAsync();
        if (user == null) return Unauthorized(new { message = "Invalid credentials" });

        var verify = _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, req.Password);
        if (verify == PasswordVerificationResult.Failed)
            return Unauthorized(new { message = "Invalid credentials" });

        var roles = new List<string> { user.Role };
        var token = _jwt.GenerateAccessToken(user, roles);
        var refreshToken = _jwt.GenerateRefreshToken();

        return Ok(new AuthResponse(token, refreshToken, DateTime.UtcNow.AddHours(1),
            UserDto.From(user)));
    }

    [HttpGet("me")]
    [Microsoft.AspNetCore.Authorization.Authorize]
    public async Task<IActionResult> Me()
    {
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var user = await _db.Users.Find(u => u.Id == userId).FirstOrDefaultAsync();
        if (user == null) return NotFound();

        return Ok(UserDto.From(user));
    }

    /// <summary>The signed-in user changes their name and delivery details. Email and role stay as they are.</summary>
    [HttpPut("me")]
    [Microsoft.AspNetCore.Authorization.Authorize]
    public async Task<IActionResult> UpdateMe([FromBody] UpdateProfileRequest req)
    {
        var userId = User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(req.FirstName))
            return BadRequest(new { message = "First name is required." });

        var user = await _db.Users.FindOneAndUpdateAsync<ApplicationUser>(u => u.Id == userId,
            Builders<ApplicationUser>.Update
                .Set(u => u.FirstName, Clean(req.FirstName, 60)!)
                .Set(u => u.LastName, Clean(req.LastName, 60) ?? "")
                .Set(u => u.Phone, Clean(req.Phone, 20))
                .Set(u => u.District, Clean(req.District, 60))
                .Set(u => u.Address, Clean(req.Address, 300)),
            new FindOneAndUpdateOptions<ApplicationUser> { ReturnDocument = ReturnDocument.After });
        return user == null ? NotFound() : Ok(UserDto.From(user));
    }

    /// <summary>Trimmed and capped; blank becomes null.</summary>
    internal static string? Clean(string? value, int max)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > max ? text[..max] : text;
    }
}
