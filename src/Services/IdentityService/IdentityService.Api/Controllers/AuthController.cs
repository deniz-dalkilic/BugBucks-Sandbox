using BugBucks.Shared.Logging.Interfaces;
using Google.Apis.Auth;
using IdentityService.Api.Models;
using IdentityService.Application.Interfaces;
using IdentityService.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace IdentityService.Api.Controllers;

[Route("api/[controller]")]
[ApiController]
public class AuthController : ControllerBase
{
    private readonly IAppLogger<AuthController> _logger;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly ITokenService _tokenService;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly GoogleAuthSettings _googleSettings;

    public AuthController(
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        ITokenService tokenService,
        IAppLogger<AuthController> logger,
        IOptions<GoogleAuthSettings> googleSettings)
    {
        _userManager = userManager;
        _signInManager = signInManager;
        _tokenService = tokenService;
        _logger = logger;
        _googleSettings = googleSettings.Value;
    }

    [HttpPost("register")]
    public async Task<IActionResult> Register([FromBody] RegisterRequest request)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        var user = new ApplicationUser
        {
            UserName = request.UserName,
            Email = request.Email,
            FullName = request.FullName,
            DateOfBirth = request.DateOfBirth,
            ExternalId = Guid.NewGuid(),
            CreatedDate = DateTime.UtcNow
        };

        var result = await _userManager.CreateAsync(user, request.Password);
        if (!result.Succeeded) return BadRequest(result.Errors);

        // Assign default role "User"
        await _userManager.AddToRoleAsync(user, "User");

        return CreatedAtAction(nameof(GetUser), new { externalId = user.ExternalId },
            new { user.ExternalId, user.UserName, user.Email });
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login([FromBody] LoginRequest request)
    {
        if (string.IsNullOrEmpty(request.UserNameOrEmail) || string.IsNullOrEmpty(request.Password))
            return BadRequest("UserNameOrEmail and Password are required.");


        ApplicationUser user = null;
        if (request.UserNameOrEmail.Contains("@"))
            user = await _userManager.FindByEmailAsync(request.UserNameOrEmail);
        else
            user = await _userManager.FindByNameAsync(request.UserNameOrEmail);

        if (user == null) return Unauthorized("User not found.");

        var signInResult = await _signInManager.CheckPasswordSignInAsync(user, request.Password, false);
        if (!signInResult.Succeeded) return Unauthorized("Invalid credentials.");

        // Retrieve user roles from UserManager
        var roles = await _userManager.GetRolesAsync(user);
        var token = await _tokenService.GenerateTokenAsync(user, roles);
        return Ok(new { token });
    }

    [HttpPost("google")]
    public async Task<IActionResult> GoogleLogin([FromBody] GoogleLoginRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.IdToken))
            return BadRequest("Google id token is required.");

        if (string.IsNullOrWhiteSpace(_googleSettings.ClientId))
        {
            _logger.LogError(new InvalidOperationException("Missing Google ClientId."),
                "Google authentication is not configured correctly.");
            return StatusCode(StatusCodes.Status500InternalServerError,
                "Google authentication is not configured.");
        }

        GoogleJsonWebSignature.Payload payload;

        try
        {
            var validationSettings = new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = new[] { _googleSettings.ClientId }
            };

            payload = await GoogleJsonWebSignature.ValidateAsync(request.IdToken, validationSettings);
        }
        catch (InvalidJwtException ex)
        {
            _logger.LogWarning("Google token validation failed: {Message}", ex.Message);
            return Unauthorized("Invalid Google token.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error validating Google token.");
            return StatusCode(StatusCodes.Status500InternalServerError, "Unable to verify Google token.");
        }

        if (payload == null || string.IsNullOrWhiteSpace(payload.Email))
            return BadRequest("Google token does not contain a valid email address.");

        var user = await _userManager.FindByEmailAsync(payload.Email);

        if (user == null)
        {
            user = new ApplicationUser
            {
                UserName = payload.Email,
                Email = payload.Email,
                EmailConfirmed = payload.EmailVerified,
                FullName = payload.Name ?? payload.Email,
                ExternalId = Guid.NewGuid(),
                CreatedDate = DateTime.UtcNow,
                UpdatedDate = DateTime.UtcNow,
                DateOfBirth = DateTime.UtcNow
            };

            var createResult = await _userManager.CreateAsync(user);
            if (!createResult.Succeeded) return BadRequest(createResult.Errors);

            await _userManager.AddToRoleAsync(user, "User");
        }
        else if (payload.EmailVerified && !user.EmailConfirmed)
        {
            user.EmailConfirmed = true;
            user.UpdatedDate = DateTime.UtcNow;
            await _userManager.UpdateAsync(user);
        }

        var roles = await _userManager.GetRolesAsync(user);
        var token = await _tokenService.GenerateTokenAsync(user, roles);

        return Ok(new { token });
    }

    [HttpGet("user/{externalId:guid}")]
    public async Task<IActionResult> GetUser(Guid externalId)
    {
        // Retrieve the currently authenticated user's ExternalId from claims
        var currentUserExternalIdClaim = User.FindFirst("ExternalId")?.Value;
        if (!Guid.TryParse(currentUserExternalIdClaim, out var currentUserExternalId)) return Unauthorized();

        var user = await _userManager.Users.FirstOrDefaultAsync(u => u.ExternalId == externalId && !u.IsDeleted);
        if (user == null)
            return NotFound();

        // If the user is not an Admin, they can only access their own data
        if (!User.IsInRole("Admin") && currentUserExternalId != externalId) return Forbid();

        return Ok(user);
    }
}