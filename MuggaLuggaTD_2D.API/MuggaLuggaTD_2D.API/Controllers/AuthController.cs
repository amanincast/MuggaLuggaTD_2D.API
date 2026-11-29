using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Tokens;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly IConfiguration _configuration;
    private readonly InviteCodeService _invites;

    public AuthController(
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        IConfiguration configuration,
        InviteCodeService invites)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _configuration = configuration;
        _invites = invites;
    }

    [HttpPost("register")]
    public async Task<ActionResult<AuthResponse>> Register([FromBody] RegisterRequest request)
    {
        var existingUser = await _userManager.FindByEmailAsync(request.Email);
        if (existingUser != null)
        {
            return BadRequest(new AuthResponse(false, null, null, null, null, null, new[] { "Email already registered" }));
        }

        // While the game is open to invited testers only, a code is spent before the account is
        // made and refunded if making it fails, so a typo in a password does not use it up.
        bool inviteOnly = _configuration.GetValue("Registration:RequireInviteCode", true);
        string? invite = inviteOnly ? InviteCodeService.Normalize(request.InviteCode) : null;
        if (inviteOnly)
        {
            var redeemed = await _invites.RedeemAsync(invite);
            if (redeemed != InviteCodeService.RedeemResult.Redeemed)
                return BadRequest(new AuthResponse(false, null, null, null, null, null, new[] { InviteCodeService.Describe(redeemed) }));
        }

        var user = new ApplicationUser
        {
            UserName = request.Username,
            Email = request.Email,
            DisplayName = request.DisplayName,
            CreatedAt = DateTime.UtcNow,
            InviteCode = invite
        };

        var result = await _userManager.CreateAsync(user, request.Password);

        if (!result.Succeeded)
        {
            if (inviteOnly) await _invites.RefundAsync(invite);
            return BadRequest(new AuthResponse(false, null, null, null, null, null, result.Errors.Select(e => e.Description)));
        }

        var token = GenerateJwtToken(user);
        var expiration = DateTime.UtcNow.AddDays(GetTokenExpirationDays());

        return Ok(new AuthResponse(true, token, expiration, user.Id, user.UserName, user.DisplayName, null));
    }

    [HttpPost("login")]
    public async Task<ActionResult<AuthResponse>> Login([FromBody] LoginRequest request)
    {
        var user = await _userManager.FindByEmailAsync(request.Email);
        if (user == null)
        {
            return Unauthorized(new AuthResponse(false, null, null, null, null, null, new[] { "Invalid email or password" }));
        }

        var result = await _signInManager.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: false);

        if (!result.Succeeded)
        {
            return Unauthorized(new AuthResponse(false, null, null, null, null, null, new[] { "Invalid email or password" }));
        }

        // Update last login
        user.LastLoginAt = DateTime.UtcNow;
        await _userManager.UpdateAsync(user);

        var token = GenerateJwtToken(user);
        var expiration = DateTime.UtcNow.AddDays(GetTokenExpirationDays());

        return Ok(new AuthResponse(true, token, expiration, user.Id, user.UserName, user.DisplayName, null));
    }

    [Authorize]
    [HttpPost("change-password")]
    public async Task<ActionResult<AuthResponse>> ChangePassword([FromBody] ChangePasswordRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null)
        {
            return Unauthorized(new AuthResponse(false, null, null, null, null, null, new[] { "User not found" }));
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user == null)
        {
            return Unauthorized(new AuthResponse(false, null, null, null, null, null, new[] { "User not found" }));
        }

        var result = await _userManager.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);

        if (!result.Succeeded)
        {
            return BadRequest(new AuthResponse(false, null, null, null, null, null, result.Errors.Select(e => e.Description)));
        }

        return Ok(new AuthResponse(true, null, null, user.Id, user.UserName, user.DisplayName, null));
    }

    /// <summary>
    /// Swaps a still-valid token for a fresh one. A client that stays signed in ("Remember me", testers 2026-11-28)
    /// calls this on launch instead of asking for the password, so a player who comes back within the token's life
    /// is never signed out. A player gone longer than that signs in again.
    /// </summary>
    [Authorize]
    [HttpPost("refresh")]
    public async Task<ActionResult<AuthResponse>> Refresh()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var user = userId == null ? null : await _userManager.FindByIdAsync(userId);
        if (user == null)
        {
            return Unauthorized(new AuthResponse(false, null, null, null, null, null, new[] { "User not found" }));
        }

        user.LastLoginAt = DateTime.UtcNow;
        await _userManager.UpdateAsync(user);

        var token = GenerateJwtToken(user);
        var expiration = DateTime.UtcNow.AddDays(GetTokenExpirationDays());

        return Ok(new AuthResponse(true, token, expiration, user.Id, user.UserName, user.DisplayName, null));
    }

    [Authorize]
    [HttpGet("me")]
    public async Task<ActionResult<object>> GetCurrentUser()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null)
        {
            return Unauthorized();
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user == null)
        {
            return NotFound();
        }

        return Ok(new
        {
            user.Id,
            user.UserName,
            user.Email,
            user.DisplayName,
            user.CreatedAt,
            user.LastLoginAt
        });
    }

    [Authorize]
    [HttpPut("me")]
    public async Task<ActionResult<object>> UpdateProfile([FromBody] UpdateProfileRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null)
        {
            return Unauthorized();
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user == null)
        {
            return NotFound();
        }

        user.DisplayName = request.DisplayName;
        await _userManager.UpdateAsync(user);

        return Ok(new
        {
            user.Id,
            user.UserName,
            user.Email,
            user.DisplayName,
            user.CreatedAt,
            user.LastLoginAt
        });
    }

    private string GenerateJwtToken(ApplicationUser user)
    {
        var key = Encoding.ASCII.GetBytes(_configuration["Jwt:Key"]!);
        var tokenHandler = new JwtSecurityTokenHandler();

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Name, user.UserName ?? string.Empty),
            new(ClaimTypes.Email, user.Email ?? string.Empty),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString())
        };

        var tokenDescriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddDays(GetTokenExpirationDays()),
            Issuer = _configuration["Jwt:Issuer"],
            Audience = _configuration["Jwt:Audience"],
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(key),
                SecurityAlgorithms.HmacSha256Signature)
        };

        var token = tokenHandler.CreateToken(tokenDescriptor);
        return tokenHandler.WriteToken(token);
    }

    private int GetTokenExpirationDays()
    {
        return int.TryParse(_configuration["Jwt:ExpirationInDays"], out var days) ? days : 7;
    }
}
