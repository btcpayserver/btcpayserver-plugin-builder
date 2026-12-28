using System.Net;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Newtonsoft.Json.Linq;
using Npgsql;
using PluginBuilder.APIModels;
using PluginBuilder.Components.PluginVersion;
using PluginBuilder.Configuration;
using PluginBuilder.Controllers.Logic;
using PluginBuilder.DataModels;
using PluginBuilder.JsonConverters;
using PluginBuilder.ModelBinders;
using PluginBuilder.Services;
using PluginBuilder.Util;
using PluginBuilder.Util.Extensions;
using PluginBuilder.ViewModels;
using PluginBuilder.ViewModels.Admin;
using PluginBuilder.ViewModels.Home;
using PluginBuilder.ViewModels.Plugin;

namespace PluginBuilder.Controllers;

[Authorize]
public class HomeController(
    DBConnectionFactory connectionFactory,
    UserManager<IdentityUser> userManager,
    SignInManager<IdentityUser> signInManager,
    EmailService emailService,
    UserVerifiedLogic userVerifiedLogic,
    PluginBuilderOptions options,
    ServerEnvironment env,
    NostrService nostrService,
    GitHostingProviderFactory gitHostingProviderFactory,
    ILogger<HomeController> logger,
    HealthCheckService healthCheckService,
    AdminSettingsCache adminSettingsCache,
    IdentityDbContext<IdentityUser> identityDbContext,
    ITurnstileVerifier turnstile,
    IpBanService ipBans,
    EmailDomainBanService emailDomainBans)
    : Controller
{
    [AllowAnonymous]
    [HttpGet("/")]
    public IActionResult HomePage(
        [ModelBinder(typeof(PluginVersionModelBinder))]
        PluginVersion? btcpayVersion = null,
        string? searchPluginName = null)
    {
        return RedirectToAction(
            User.Identity?.IsAuthenticated == true
                ? nameof(Dashboard)
                : nameof(AllPlugins)
        );
    }

    // auth methods

    [HttpGet("/dashboard")]
    public async Task<IActionResult> Dashboard()
    {
        await using var conn = await connectionFactory.Open();
        var rows =
            await conn
                .QueryAsync<(long id, string state, string? manifest_info, string? build_info, DateTimeOffset created_at, bool published, bool pre_release,
                    string slug, string? identifier)>
                (@"SELECT id, state, manifest_info, build_info, created_at, v.ver IS NOT NULL, v.pre_release, p.slug, p.identifier
                        FROM builds b
                            LEFT JOIN versions v ON b.plugin_slug=v.plugin_slug AND b.id=v.build_id
                            JOIN plugins p ON p.slug = b.plugin_slug
                            JOIN users_plugins up ON up.plugin_slug = b.plugin_slug
                        WHERE up.user_id = @userId
                        ORDER BY created_at DESC
                        LIMIT 50", new { userId = userManager.GetUserId(User) });
        BuildListViewModel vm = new();
        foreach (var row in rows)
        {
            BuildListViewModel.BuildViewModel b = new();
            var buildInfo = row.build_info is null ? null : BuildInfo.Parse(row.build_info);
            var manifest = row.manifest_info is null ? null : PluginManifest.Parse(row.manifest_info);
            vm.Builds.Add(b);
            b.BuildId = row.id;
            b.State = row.state;
            b.Commit = buildInfo?.GitCommit?.Substring(0, 8);
            b.Repository = buildInfo?.GitRepository;
            b.GitRef = buildInfo?.GitRef;
            b.Version = PluginVersionViewModel.CreateOrNull(manifest?.Version?.ToString(), row.published, row.pre_release, row.state, row.slug);
            b.Date = (DateTimeOffset.UtcNow - row.created_at).ToTimeAgo();
            b.RepositoryLink = PluginController.GetUrl(buildInfo, gitHostingProviderFactory);
            b.DownloadLink = buildInfo?.Url;
            b.Error = buildInfo?.Error;
            b.PluginSlug = row.slug;
            b.PluginIdentifier = row.identifier ?? row.slug;
        }

        return View("Views/Plugin/Dashboard", vm);
    }

    [HttpPost("/logout")]
    public async Task<IActionResult> Logout()
    {
        await signInManager.SignOutAsync();
        return RedirectToAction(nameof(Login));
    }

    [AllowAnonymous]
    [HttpGet("/login")]
    public IActionResult Login()
    {
        return View(new LoginViewModel());
    }

    [AllowAnonymous]
    [HttpPost("/login")]
    [EnableRateLimiting(Policies.LoginRateLimit)]
    public async Task<IActionResult> Login(LoginViewModel model, string? returnUrl = null)
    {
        ViewData["ReturnUrl"] = returnUrl;
        if (!ModelState.IsValid)
            return View(model);
        var user = await userManager.FindByEmailAsync(model.Email);
        if (user is null)
        {
            ModelState.AddModelError(string.Empty, "Invalid login attempt.");
            return View(model);
        }

        if (userVerifiedLogic.IsEmailVerificationRequiredForLogin)
        {
            var principal = await signInManager.CreateUserPrincipalAsync(user);
            var isVerified = await userVerifiedLogic.IsUserEmailVerifiedForLogin(principal);

            if (!isVerified)
            {
                // Check the password before sending email, without creating a session or a pending 2FA cookie.
                var passwordResult = await signInManager.CheckPasswordSignInAsync(user, model.Password, true);
                if (!passwordResult.Succeeded)
                {
                    ModelState.AddModelError(string.Empty, "Invalid login attempt.");
                    return View(model);
                }

                var token = await userManager.GenerateEmailConfirmationTokenAsync(user);
                var link = Url.Action(nameof(ConfirmEmail), "Home",
                    new { uid = user.Id, token }, Request.Scheme, Request.Host.ToString())!;
                var email = user.Email!;
                var sent = await emailService.SendVerifyEmail(email, link);
                TempData[TempDataConstant.WarningMessage] = sent
                    ? "Please confirm your email to sign in. We've sent a confirmation link to your account email."
                    : "We couldn't send the verification email. Please try again in a moment, or contact support if the problem persists.";
                return View(model);
            }
        }

        // Identity checks the password and either signs in or creates its pending two-factor user cookie.
        var result = await signInManager.PasswordSignInAsync(user, model.Password, model.RememberMe, true);
        if (result.RequiresTwoFactor)
            return RedirectToAction(nameof(LoginWith2fa), new { returnUrl, rememberMe = model.RememberMe });
        if (result.Succeeded)
            return RedirectToLocal(returnUrl);

        ModelState.AddModelError(string.Empty, "Invalid login attempt.");
        return View(model);
    }

    [AllowAnonymous]
    [HttpGet("/login/2fa")]
    public async Task<IActionResult> LoginWith2fa(bool rememberMe, string? returnUrl = null)
    {
        // Reachable only after the password step, which leaves Identity's two-factor user cookie.
        if (await signInManager.GetTwoFactorAuthenticationUserAsync() is null)
            return RedirectToAction(nameof(Login), new { returnUrl });

        ViewData["ReturnUrl"] = returnUrl;
        return View(new LoginWith2faViewModel { RememberMe = rememberMe });
    }

    [AllowAnonymous]
    [HttpPost("/login/2fa")]
    [EnableRateLimiting(Policies.TwoFactorRateLimit)]
    public async Task<IActionResult> LoginWith2fa(LoginWith2faViewModel model, string? returnUrl = null)
    {
        ViewData["ReturnUrl"] = returnUrl;
        if (await signInManager.GetTwoFactorAuthenticationUserAsync() is null)
            return RedirectToAction(nameof(Login), new { returnUrl });
        if (!ModelState.IsValid)
            return View(model);

        // A wrong code counts towards the same lockout as a wrong password (Identity's AccessFailed).
        var result = await signInManager.TwoFactorAuthenticatorSignInAsync(
            TwoFactorSetup.NormalizeCode(model.TwoFactorCode), model.RememberMe, model.RememberMachine);
        if (result.Succeeded)
            return RedirectToLocal(returnUrl);

        ModelState.AddModelError(string.Empty, result.IsLockedOut
            ? "Too many failed attempts. Try again in a few minutes."
            : "Invalid authenticator code.");
        return View(model);
    }

    [AllowAnonymous]
    [HttpGet("/login/recovery-code")]
    public async Task<IActionResult> LoginWithRecoveryCode(string? returnUrl = null)
    {
        if (await signInManager.GetTwoFactorAuthenticationUserAsync() is null)
            return RedirectToAction(nameof(Login), new { returnUrl });

        ViewData["ReturnUrl"] = returnUrl;
        return View(new LoginWithRecoveryCodeViewModel());
    }

    [AllowAnonymous]
    [HttpPost("/login/recovery-code")]
    [EnableRateLimiting(Policies.TwoFactorRateLimit)]
    public async Task<IActionResult> LoginWithRecoveryCode(LoginWithRecoveryCodeViewModel model, string? returnUrl = null)
    {
        ViewData["ReturnUrl"] = returnUrl;
        var user = await signInManager.GetTwoFactorAuthenticationUserAsync();
        if (user is null)
            return RedirectToAction(nameof(Login), new { returnUrl });
        if (!ModelState.IsValid)
            return View(model);

        // Identity's recovery-code sign-in does not perform the eligibility check used by authenticator sign-in.
        if (!await signInManager.CanSignInAsync(user))
        {
            ModelState.AddModelError(string.Empty, "Invalid login attempt.");
            return View(model);
        }
        if (userManager.SupportsUserLockout && await userManager.IsLockedOutAsync(user))
        {
            ModelState.AddModelError(string.Empty, "Too many failed attempts. Try again in a few minutes.");
            return View(model);
        }

        // Each recovery code works once: Identity removes it when it is redeemed.
        var result = await signInManager.TwoFactorRecoveryCodeSignInAsync(TwoFactorSetup.NormalizeRecoveryCode(model.RecoveryCode));
        if (result.Succeeded)
            return RedirectToLocal(returnUrl);

        ModelState.AddModelError(string.Empty, result.IsLockedOut
            ? "Too many failed attempts. Try again in a few minutes."
            : "Invalid recovery code.");
        return View(model);
    }

    [AllowAnonymous]
    [HttpGet("/register")]
    public IActionResult Register(string? returnUrl = null)
    {
        if (!adminSettingsCache.RegistrationEnabled)
            return RegistrationUnavailable();

        ViewData["ReturnUrl"] = returnUrl;
        return View(new RegisterViewModel());
    }

    [AllowAnonymous]
    [HttpPost("/register")]
    [EnableRateLimiting(Policies.PublicApiRateLimit)]
    public async Task<IActionResult> Register(RegisterViewModel model, string? returnUrl = null)
    {
        if (!adminSettingsCache.RegistrationEnabled)
            return RegistrationUnavailable();

        ViewData["ReturnUrl"] = returnUrl;
        var signupIp = GetClientIp();
        if (!ModelState.IsValid || !await VerifyTurnstileAsync(signupIp))
            return View(model);

        IdentityUser user = new() { UserName = model.Email, Email = model.Email };
        // Keep the account and its signup IP in the same transaction.
        await using (var registration = await identityDbContext.Database.BeginTransactionAsync(HttpContext.RequestAborted))
        {
            var connection = (NpgsqlConnection)identityDbContext.Database.GetDbConnection();
            var transaction = (NpgsqlTransaction)registration.GetDbTransaction();
            if (await emailDomainBans.IsBanned(connection, transaction, model.Email, HttpContext.RequestAborted))
            {
                ModelState.AddModelError(nameof(model.Email), "Please provide a valid email address.");
                return View(model);
            }

            if (signupIp is not null && await ipBans.IsBanned(connection, transaction, signupIp, HttpContext.RequestAborted))
            {
                ModelState.AddModelError(nameof(model.Email), "Please provide a valid email address.");
                return View(model);
            }

            var result = await userManager.CreateAsync(user, model.Password);
            if (!result.Succeeded)
            {
                foreach (var error in result.Errors)
                    ModelState.AddModelError("", error.Description);
                return View(model);
            }
            if (signupIp is not null)
                await connection.ExecuteAsync(new CommandDefinition("""
                    UPDATE "AspNetUsers" SET "SignupIp" = CAST(@ip AS inet) WHERE "Id" = @id
                    """, new { ip = signupIp.ToString(), id = user.Id }, transaction, cancellationToken: HttpContext.RequestAborted));
            await registration.CommitAsync(HttpContext.RequestAborted);
        }

        await using var conn = await connectionFactory.Open();

        var admins = await userManager.GetUsersInRoleAsync(Roles.ServerAdmin);
        var isAdminReg = admins.Count == 0 || (model.IsAdmin && env.CheatMode);
        if (isAdminReg)
            await userManager.AddToRoleAsync(user, Roles.ServerAdmin);

        // check if it's not admin and we are requiring email verifications
        var emailSettings = await emailService.GetEmailSettingsFromDb();
        if (!isAdminReg && emailSettings?.PasswordSet == true)
        {
            var token = await userManager.GenerateEmailConfirmationTokenAsync(user);
            var link = Url.Action(nameof(ConfirmEmail), "Home", new { uid = user.Id, token },
                Request.Scheme, Request.Host.ToString());

            var sent = await emailService.SendVerifyEmail(model.Email, link!);
            if (sent)
                return RedirectToAction(nameof(VerifyEmail), new { email = user.Email });
            TempData[TempDataConstant.WarningMessage] =
                "Your account was created, but we couldn't send the verification email. Please try signing in again to resend it, or contact support if the problem persists.";
            return RedirectToAction(nameof(Login));

        }

        await signInManager.SignInAsync(user, false);
        return RedirectToLocal(returnUrl);
    }

    private IPAddress? GetClientIp()
    {
        // Public requests enter through nginx, which appends the connection IP to X-Forwarded-For.
        // Forwarded-header middleware uses that last entry, ignoring earlier client-supplied values.
        var ip = HttpContext.Connection.RemoteIpAddress;
        return ip?.IsIPv4MappedToIPv6 == true ? ip.MapToIPv4() : ip;
    }

    private async Task<bool> VerifyTurnstileAsync(IPAddress? clientIp)
    {
        if (!turnstile.Enabled)
            return true;

        var token = Request.HasFormContentType ? Request.Form[TurnstileVerifier.ResponseField].ToString() : null;
        if (await turnstile.VerifyAsync(token, clientIp?.ToString(), HttpContext.RequestAborted))
            return true;

        ModelState.AddModelError(string.Empty, "Please complete the human check and try again.");
        return false;
    }

    private IActionResult RegistrationUnavailable()
    {
        HttpContext.Items[UIErrorController.ErrorDetailsKey] = "Registration is temporarily disabled.";
        return StatusCode(StatusCodes.Status503ServiceUnavailable);
    }


    [AllowAnonymous]
    [HttpGet("public/plugins")]
    [EnableRateLimiting(Policies.PublicApiRateLimit)]
    public async Task<IActionResult> AllPlugins(
        [ModelBinder(typeof(BtcPayHostVersionModelBinder))]
        PluginVersion? btcpayVersion = null, bool includePreRelease = false, string? searchPluginName = null, string sort = "smart")
    {
        searchPluginName = searchPluginName.StripControlCharacters()?.Trim();

        await using var conn = await connectionFactory.Open();

        var query = $"""
                     WITH review_stats AS (
                       SELECT
                         plugin_slug,
                         AVG(rating) AS avg_rating,
                         COUNT(*)    AS total_reviews
                       FROM plugin_reviews
                       GROUP BY plugin_slug
                     )
                     SELECT
                       lv.plugin_slug,
                       lv.ver,
                       p.settings,
                       p.visibility,
                       b.id,
                       b.manifest_info,
                       b.build_info,
                       COALESCE(rs.avg_rating, 0.0) AS avg_rating,
                       COALESCE(rs.total_reviews, 0) AS total_reviews
                     FROM get_latest_versions(@btcpayVersion, @includePreRelease) lv
                     JOIN builds  b ON b.plugin_slug = lv.plugin_slug AND b.id = lv.build_id
                     JOIN plugins p ON b.plugin_slug = p.slug
                     LEFT JOIN review_stats rs ON rs.plugin_slug = lv.plugin_slug
                     WHERE b.manifest_info IS NOT NULL
                       AND b.build_info IS NOT NULL
                       AND (
                           p.visibility = 'listed'
                           OR (
                               p.visibility = 'unlisted'
                               AND @hasSearchTerm = true
                               AND (
                                   p.slug = @searchTerm
                                   OR p.identifier = @searchTerm
                                   OR LOWER(BTRIM(p.settings->>'pluginTitle') COLLATE "pg_c_utf8") = LOWER(@searchTerm COLLATE "pg_c_utf8")
                               )
                           )
                       )
                       AND (
                           @hasSearchTerm = false
                           OR (
                               p.slug ILIKE @searchPattern
                               OR p.identifier = @searchTerm
                               OR LOWER(BTRIM(p.settings->>'pluginTitle') COLLATE "pg_c_utf8") = LOWER(@searchTerm COLLATE "pg_c_utf8")
                               OR (p.settings->>'pluginTitle') COLLATE "pg_c_utf8" ILIKE @searchPattern
                               OR b.build_info->>'gitRepository' ILIKE @searchPattern
                           ))
                     ORDER BY {OrderByClause()}
                     """;

        // be careful not to introduce sql injection here
        string OrderByClause()
        {
            const string pluginNameExpr = "p.settings->>'pluginTitle'";
            var orderByClause = sort.ToLowerInvariant() switch
            {
                "rating" => $"rs.avg_rating DESC NULLS LAST, rs.total_reviews DESC, b.created_at DESC, {pluginNameExpr}",
                "recent" => $"b.created_at DESC, {pluginNameExpr}",
                "alpha" => pluginNameExpr,
                _ => $"""
                      (
                          (COALESCE(rs.avg_rating, 0.0) * 10)
                          + GREATEST(0, 30 - DATE_PART('day', NOW() - b.created_at))
                          + LEAST(LN(1 + COALESCE(rs.total_reviews, 0)) * 5, 40)
                      ) DESC,
                      {pluginNameExpr}
                      """
            };
            return orderByClause;
        }

        var rows = await conn
            .QueryAsync<(string plugin_slug, int[] ver, string settings, PluginVisibilityEnum visibility, long id, string manifest_info, string build_info, decimal avg_rating, int total_reviews
                )>(
                query,
                new
                {
                    btcpayVersion = btcpayVersion?.VersionParts,
                    includePreRelease,
                    searchTerm = searchPluginName,
                    searchPattern = $"%{searchPluginName}%",
                    hasSearchTerm = !string.IsNullOrWhiteSpace(searchPluginName)
                });

        rows.TryGetNonEnumeratedCount(out var count);
        List<PublishedPlugin> versions = new(count);
        versions.AddRange(rows.Select(r =>
        {
            var manifestInfo = JObject.Parse(r.manifest_info);
            var settings = SafeJson.Deserialize<PluginSettings>(r.settings);
            return new PublishedPlugin
            {
                PluginTitle = settings?.PluginTitle,
                Description = settings?.Description ?? manifestInfo["Description"]?.ToString(),
                ProjectSlug = r.plugin_slug,
                Version = string.Join('.', r.ver),
                BuildInfo = JObject.Parse(r.build_info),
                ManifestInfo = manifestInfo,
                PluginLogo = settings?.Logo,
                IsUnlisted = r.visibility == PluginVisibilityEnum.Unlisted,
                RatingSummary = new PluginRatingSummary
                {
                    Average = r.avg_rating,
                    TotalReviews = r.total_reviews
                }
            };
        }));
        return View(versions);
    }

    [AllowAnonymous]
    [HttpGet("public/plugins/{pluginSlug}")]
    [EnableRateLimiting(Policies.PublicApiRateLimit)]
    public async Task<IActionResult> GetPluginDetails(
        [ModelBinder(typeof(PluginSlugModelBinder))]
        PluginSlug pluginSlug,
        [ModelBinder(typeof(PluginVersionModelBinder))]
        PluginVersion? version = null,
        [ModelBinder(typeof(BtcPayHostVersionModelBinder))]
        PluginVersion? btcpayVersion = null,
        bool includePreRelease = false,
        [FromQuery] PluginDetailsViewModel? model = null)
    {
        if (pluginSlug is null)
            return NotFound();

        model ??= new PluginDetailsViewModel();
        model.Skip = Math.Max(0, model.Skip);
        model.Count = Math.Clamp(model.Count, 1, 500);

        var sort = string.Equals(model.Sort, "helpful", StringComparison.OrdinalIgnoreCase) ? "helpful" : "newest";

        if (model.RatingFilter is < 1 or > 5)
            model.RatingFilter = null;

        var userId = User.Identity?.IsAuthenticated == true ? userManager.GetUserId(User) : null;
        var isAdmin = User.Identity?.IsAuthenticated == true && User.IsInRole(Roles.ServerAdmin);

        var orderBy = sort == "helpful"
            ? " (hv.up_count - hv.down_count) DESC, r.created_at DESC "
            : " r.created_at DESC ";

        var versionFilter = version is null ? string.Empty : "AND v.ver = @version";
        var versionSource = btcpayVersion is null
            ? "versions v"
            : "get_all_versions(@btcpayVersion, @includePreRelease) gv JOIN versions v ON v.plugin_slug = gv.plugin_slug AND v.ver = gv.ver";
        var versionsQuery = btcpayVersion is null
            ? """
              SELECT array_agg(array_to_string(ver, '.') ORDER BY ver DESC)
              FROM versions
              WHERE plugin_slug = v.plugin_slug
              """
            : """
              SELECT array_agg(array_to_string(gv.ver, '.') ORDER BY gv.ver DESC)
              FROM get_all_versions(@btcpayVersion, @includePreRelease) gv
              WHERE gv.plugin_slug = v.plugin_slug
              """;
        var versionPreReleasesQuery = btcpayVersion is null
            ? """
              SELECT array_agg(pre_release ORDER BY ver DESC)
              FROM versions
              WHERE plugin_slug = v.plugin_slug
              """
            : """
              SELECT array_agg(vv.pre_release ORDER BY gv.ver DESC)
              FROM get_all_versions(@btcpayVersion, @includePreRelease) gv
              JOIN versions vv ON vv.plugin_slug = gv.plugin_slug AND vv.ver = gv.ver
              WHERE gv.plugin_slug = v.plugin_slug
              """;
        var prms = new
        {
            pluginSlug = pluginSlug.ToString(),
            version = version?.VersionParts,
            btcpayVersion = btcpayVersion?.VersionParts,
            includePreRelease,
            currentUserId = userId,
            isAdmin,
            skip = model.Skip,
            take = model.Count,
            sort,
            rating = model.RatingFilter
        };

        var sql =
                @"
                         -- FIRST QUERY
                         SELECT
                           v.plugin_slug,
                           array_to_string(v.ver, '.') AS ver_str,
                           array_to_string(v.btcpay_min_ver, '.') AS btcpay_min_ver,
                           array_to_string(v.btcpay_max_ver, '.') AS btcpay_max_ver,
                           v.changelog,
                           p.settings,
                           b.manifest_info,
                           b.build_info,
                           p.visibility,
                           (SELECT b2.created_at
                              FROM builds b2
                             WHERE b2.plugin_slug = v.plugin_slug
                             ORDER BY b2.id ASC
                             LIMIT 1) AS created_at,
                           (" + versionsQuery + @") AS versions,
                           (" + versionPreReleasesQuery + @") AS version_pre_releases
                         FROM " + versionSource + @"
                         JOIN builds  b ON b.plugin_slug = v.plugin_slug AND b.id = v.build_id
                         JOIN plugins p ON b.plugin_slug = p.slug
                         WHERE v.plugin_slug = @pluginSlug
                           " + versionFilter + @"
                           AND b.manifest_info IS NOT NULL
                           AND b.build_info  IS NOT NULL
                           AND (
                                 p.visibility <> 'hidden'
                                 OR @isAdmin
                                 OR (
                                     @currentUserId IS NOT NULL AND EXISTS (
                                         SELECT 1 FROM users_plugins up
                                         WHERE up.plugin_slug = v.plugin_slug AND up.user_id = @currentUserId
                                     )
                                 )
                               )
                         ORDER BY v.ver DESC
                         LIMIT 1;

                        -- SECOND QUERY
                        SELECT
                          COALESCE(AVG(rating), 0) AS ""Average"",
                          COUNT(*)                            AS ""TotalReviews"",
                          COUNT(*) FILTER (WHERE rating = 1)  AS ""C1"",
                          COUNT(*) FILTER (WHERE rating = 2)  AS ""C2"",
                          COUNT(*) FILTER (WHERE rating = 3)  AS ""C3"",
                          COUNT(*) FILTER (WHERE rating = 4)  AS ""C4"",
                          COUNT(*) FILTER (WHERE rating = 5)  AS ""C5""
                        FROM plugin_reviews
                        WHERE plugin_slug = @pluginSlug;

                        -- THIRD QUERY
                        SELECT
                          r.id AS Id,
                          u.username AS ""AuthorDisplay"",
                          u.profile_url AS ""AuthorUrl"",
                          u.avatar_url AS ""AuthorAvatarUrl"",
                          r.rating AS Rating,
                          r.body AS Body,
                          array_to_string(r.plugin_version, '.')::text AS ""PluginVersion"",
                          r.created_at AS ""CreatedAt"",
                          COALESCE(hv.up_count, 0)   AS ""UpCount"",
                          COALESCE(hv.down_count, 0) AS ""DownCount"",
                          ( @currentUserId IS NOT NULL AND u.user_id = @currentUserId ) AS ""IsReviewOwner"",
                          CASE
                            WHEN @currentUserId IS NULL THEN NULL
                            WHEN r.helpful_voters ? @currentUserId
                              THEN (r.helpful_voters ->> @currentUserId)::boolean
                            ELSE NULL
                          END AS ""UserVoteHelpful""
                        FROM plugin_reviews r
                        LEFT JOIN plugin_reviewers u ON u.id = r.reviewer_id
                        LEFT JOIN LATERAL (
                          SELECT
                            COUNT(*) FILTER (WHERE kv.value::boolean)      AS up_count,
                            COUNT(*) FILTER (WHERE NOT kv.value::boolean)  AS down_count
                          FROM jsonb_each_text(COALESCE(r.helpful_voters, '{}'::jsonb)) kv
                        ) hv ON TRUE
                        WHERE r.plugin_slug = @pluginSlug AND (@rating IS NULL OR r.rating = @rating)
                        ORDER BY " + orderBy + @"
                        OFFSET @skip LIMIT @take;"
            ;

        await using var conn = await connectionFactory.Open();
        await using var multi = await conn.QueryMultipleAsync(sql, prms);

        //first
        var pluginDetails = await multi.ReadFirstOrDefaultAsync<dynamic>();
        if (pluginDetails is null)
            return NotFound();
        var versionLabels = (pluginDetails.versions as IEnumerable<string> ?? Enumerable.Empty<string>()).ToList();
        var versionPreReleases = (pluginDetails.version_pre_releases as IEnumerable<bool> ?? Enumerable.Empty<bool>()).ToList();
        var versions = versionLabels
            .Select((v, i) => new PluginDetailsVersionViewModel
            {
                Version = v,
                PreRelease = i < versionPreReleases.Count && versionPreReleases[i]
            })
            .ToList();

        //second
        var summary = await multi.ReadFirstOrDefaultAsync<PluginRatingSummary>() ?? new PluginRatingSummary();

        // third
        var items = (await multi.ReadAsync<Review>()).ToList();

        var settings = SafeJson.Deserialize<PluginSettings>((string)pluginDetails.settings);
        var manifestInfo = JObject.Parse((string)pluginDetails.manifest_info);
        var plugin = new PublishedPlugin
        {
            PluginTitle = settings?.PluginTitle,
            Description = settings?.Description ?? manifestInfo["Description"]?.ToString(),
            ProjectSlug = pluginSlug.ToString(),
            ManifestInfo = manifestInfo,
            PluginLogo = settings?.Logo,
            Changelog = (string?)pluginDetails.changelog,
            Documentation = settings?.Documentation,
            VideoUrl = settings?.VideoUrl,
            Images = settings?.Images,
            Version = (string)pluginDetails.ver_str,
            BTCPayMinVersion = (string?)pluginDetails.btcpay_min_ver is { Length: > 0 } min ? min.Trim() : null,
            BTCPayMaxVersion = (string?)pluginDetails.btcpay_max_ver is { Length: > 0 } max ? max.Trim() : null,
            BuildInfo = JObject.Parse((string)pluginDetails.build_info),
            CreatedDate = (DateTimeOffset)pluginDetails.created_at,
            RatingSummary = summary
        };

        var primaryOwnerId = await conn.RetrievePluginPrimaryOwner(pluginSlug);
        var ownerSettings = await conn.GetAccountDetailSettings(primaryOwnerId!) ?? new AccountSettings();
        var ownerGithubHandle = ExternalAccountVerificationService.GetGithubHandle(ownerSettings.Github);
        string? ownerGithubUrl = null;
        if (!string.IsNullOrWhiteSpace(ownerGithubHandle))
            ownerGithubUrl = $"{ExternalProfileUrls.GithubBaseUrl}{Uri.EscapeDataString(ownerGithubHandle)}";

        string? ownerNostrUrl = null;
        var ownerNpub = ownerSettings.Nostr?.Npub?.Trim();
        if (!string.IsNullOrWhiteSpace(ownerNpub))
            ownerNostrUrl = string.Format(ExternalProfileUrls.PrimalProfileFormat, Uri.EscapeDataString(ownerNpub));

        var pluginContributors = GithubService.LoadSnapshot(options.PluginDataDir, pluginSlug);
        if (pluginContributors.Count == 0)
        {
            var provider = gitHostingProviderFactory.GetProvider(plugin.gitRepository);
            if (provider != null)
            {
                pluginContributors = await provider.GetContributorsAsync(plugin.gitRepository, plugin.pluginDir);
                if (pluginContributors.Count > 0)
                    await GithubService.SaveSnapshot(options.PluginDataDir, pluginSlug, pluginContributors);
            }
        }

        var vm = new PluginDetailsViewModel
        {
            Plugin = plugin,
            Sort = sort,
            Skip = model.Skip,
            Count = model.Count,
            Reviews = items,
            IsAdmin = isAdmin,
            IsOwner = userId != null && userId == primaryOwnerId,
            PluginVersions = versions,
            ShowHiddenNotice = Enum.Parse<PluginVisibilityEnum>((string)pluginDetails.visibility, true) == PluginVisibilityEnum.Hidden,
            Contributors = pluginContributors,
            RatingFilter = model.RatingFilter,
            OwnerGithubUrl = ownerGithubUrl,
            OwnerNostrUrl = ownerNostrUrl,
            EmbedMode = Request.IsEmbeddedMode()
        };
        return View(vm);
    }

    [HttpPost("public/plugins/{pluginSlug}/reviews/upsert")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpsertReview(
        [ModelBinder(typeof(PluginSlugModelBinder))]
        PluginSlug pluginSlug, int rating, string? body, string? pluginVersion)
    {
        if (rating is < 1 or > 5)
            return BadRequest("Invalid rating");

        var userId = userManager.GetUserId(User);
        if (string.IsNullOrEmpty(userId))
            return Forbid();

        await using var conn = await connectionFactory.Open();

        var isOwner = await conn.UserOwnsPlugin(userId, pluginSlug);
        if (isOwner)
        {
            TempData[TempDataConstant.WarningMessage] = "You cannot review your own plugin.";
            return RedirectToAction(nameof(GetPluginDetails), "Home", new { pluginSlug = pluginSlug.ToString() });
        }

        var reviewerAccountDetails = await conn.GetAccountDetailSettings(userId) ?? new AccountSettings();
        if (string.IsNullOrEmpty(reviewerAccountDetails.Github) &&
            (reviewerAccountDetails.Nostr == null || string.IsNullOrEmpty(reviewerAccountDetails.Nostr?.Npub)))
        {
            TempData[TempDataConstant.WarningMessage] = "You need to verify your GitHub or Nostr account in order to review plugins";
            return RedirectToAction(nameof(AccountController.AccountDetails), "Account");
        }

        int[]? pluginVersionParts = null;
        if (!string.IsNullOrWhiteSpace(pluginVersion) && PluginVersion.TryParse(pluginVersion, out var v))
            pluginVersionParts = v.VersionParts;
        PluginReviewViewModel reviewViewModel = new()
        {
            PluginSlug = pluginSlug.ToString(),
            Rating = rating,
            Body = body,
            PluginVersion = pluginVersionParts
        };
        reviewViewModel.ReviewerId = await conn.CreateOrUpdatePluginReviewer(await UpdatePluginReviewerData(reviewerAccountDetails, userId));
        await conn.UpsertPluginReview(reviewViewModel);

        var sort = Request.Query["sort"].ToString();
        var url = Url.Action(nameof(GetPluginDetails), "Home", new
        {
            pluginSlug = pluginSlug.ToString(),
            sort = string.IsNullOrEmpty(sort) ? null : sort
        });
        return Redirect((url ?? "/") + "#reviews");
    }

    private async Task<ImportReviewViewModel> UpdatePluginReviewerData(AccountSettings settings, string userId)
    {
        ImportReviewViewModel importReviewModel = new()
        {
            SelectedUserId = userId,
            LinkExistingUser = true
        };
        if (!string.IsNullOrEmpty(settings.Github))
        {
            var githubProfile = ExternalAccountVerificationService.GetGithubIdentity(settings.Github);

            importReviewModel.ReviewerName = githubProfile?.Login;
            importReviewModel.ReviewerProfileUrl = githubProfile?.HtmlUrl;
            importReviewModel.ReviewerAvatarUrl = githubProfile?.AvatarUrl;
        }
        else if (settings.Nostr != null && !string.IsNullOrEmpty(settings.Nostr.Npub))
        {
            var nostr = settings.Nostr;
            importReviewModel.ReviewerProfileUrl = string.Format(ExternalProfileUrls.PrimalProfileFormat, Uri.EscapeDataString(nostr.Npub));
            importReviewModel.ReviewerName = string.IsNullOrWhiteSpace(nostr.Profile?.Name)
                ? nostr.Npub.Length >= 8
                    ? $"{nostr.Npub[..8]}…"
                    : nostr.Npub
                : nostr.Profile.Name;
            importReviewModel.ReviewerAvatarUrl = !string.IsNullOrWhiteSpace(nostr.Profile?.PictureUrl) &&
                                                  Uri.TryCreate(nostr.Profile.PictureUrl, UriKind.Absolute, out var avatarUri) &&
                                                  (avatarUri.Scheme == Uri.UriSchemeHttp || avatarUri.Scheme == Uri.UriSchemeHttps)
                ? nostr.Profile.PictureUrl
                : null;

            try
            {
                var pubKey = nostrService.NpubToHexPub(nostr.Npub);
                var nostrProfile = await nostrService.GetNostrProfileByAuthorHexAsync(pubKey);
                if (nostrProfile is not null)
                {
                    importReviewModel.ReviewerName = nostrProfile.Name;
                    importReviewModel.ReviewerAvatarUrl = nostrProfile.PictureUrl;
                    return importReviewModel;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error while retrieving nostr profile for {Npub}", nostr.Npub);
            }
        }

        return importReviewModel;
    }

    [HttpPost("public/plugins/{pluginSlug}/reviews/{id:long}/vote")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> VoteReview(
        [ModelBinder(typeof(PluginSlugModelBinder))]
        PluginSlug pluginSlug,
        long id,
        bool isHelpful)
    {
        var userId = userManager.GetUserId(User);
        if (string.IsNullOrEmpty(userId))
            return Forbid();

        await using var conn = await connectionFactory.Open();

        var current = await conn.GetReviewHelpfulVoteAsync(pluginSlug, id, userId);

        var ok = current == isHelpful
            ? await conn.RemoveReviewHelpfulVoteAsync(pluginSlug, id, userId)
            : await conn.UpsertReviewHelpfulVoteAsync(pluginSlug, id, userId, isHelpful);

        if (!ok)
            TempData[TempDataConstant.WarningMessage] = "Error while updating review helpful vote";

        var url = Url.Action(nameof(GetPluginDetails), new
        {
            pluginSlug = pluginSlug.ToString()
        });
        return Redirect((url ?? "/") + "#reviews");
    }

    [HttpPost("public/plugins/{pluginSlug}/reviews/{id:long}/delete")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteReview(
        [ModelBinder(typeof(PluginSlugModelBinder))]
        PluginSlug pluginSlug,
        long id)
    {
        var userId = userManager.GetUserId(User);
        if (string.IsNullOrEmpty(userId))
            return Forbid();

        var isAdmin = User.Identity?.IsAuthenticated == true && User.IsInRole(Roles.ServerAdmin);

        await using var conn = await connectionFactory.Open();

        var ok = await conn.DeleteReviewAsync(pluginSlug, id, userId, isAdmin);

        if (!ok)
            TempData[TempDataConstant.WarningMessage] = "Error while deleting review";

        var url = Url.Action(nameof(GetPluginDetails), new
        {
            pluginSlug = pluginSlug.ToString()
        });
        return Redirect((url ?? "/") + "#reviews");
    }

    [AllowAnonymous]
    [HttpGet("/VerifyEmail")]
    public IActionResult VerifyEmail(string email)
    {
        return View(model: email);
    }

    [AllowAnonymous]
    [HttpGet("/ConfirmEmail")]
    public async Task<IActionResult> ConfirmEmail(string uid, string token)
    {
        ConfirmEmailViewModel model = new();

        var user = await userManager.FindByIdAsync(uid);
        if (user is not null)
        {
            var result = await userManager.ConfirmEmailAsync(user, token);
            model.Email = user.Email!;
            model.EmailConfirmed = result.Succeeded;
        }

        return View(model);
    }


    [AllowAnonymous]
    [HttpGet("/UpdateEmail")]
    public async Task<IActionResult> VerifyEmailUpdate(string uid, string token)
    {
        ConfirmEmailViewModel model = new();
        // Commit the email, username, and pending email together.
        await using var transaction = await identityDbContext.Database.BeginTransactionAsync();
        var conn = (NpgsqlConnection)identityDbContext.Database.GetDbConnection();
        var user = await userManager.FindByIdAsync(uid);
        if (user is null)
            return View("ConfirmEmail", model);

        var settings = await conn.GetAccountDetailSettings(user.Id);
        if (string.IsNullOrEmpty(settings?.PendingNewEmail))
            return View("ConfirmEmail", model);

        var newEmail = settings.PendingNewEmail;
        var normalizedEmail = userManager.NormalizeEmail(newEmail);
        if (await userManager.Users.AnyAsync(u => u.Id != user.Id && u.NormalizedEmail == normalizedEmail))
            return View("ConfirmEmail", model);

        var result = await userManager.ChangeEmailAsync(user, settings.PendingNewEmail, token);
        model.Email = settings.PendingNewEmail;
        if (!result.Succeeded)
            return View("ConfirmEmail", model);

        var setUsernameResult = await userManager.SetUserNameAsync(user, settings.PendingNewEmail);
        model.EmailConfirmed = setUsernameResult.Succeeded;
        if (model.EmailConfirmed)
        {
            settings.PendingNewEmail = string.Empty;
            await conn.SetAccountDetailSettings(settings, user.Id);
            await transaction.CommitAsync();
        }

        return View("ConfirmEmail", model);
    }

    // password reset flow

    [AllowAnonymous]
    [HttpGet("/passwordreset")]
    public IActionResult PasswordReset(string email, string code)
    {
        if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(code))
        {
            TempData[TempDataConstant.WarningMessage] = "Invalid password reset link.";
            return RedirectToAction(nameof(Login));
        }

        var model = new PasswordResetViewModel { Email = email, PasswordResetToken = code };
        return View(model);
    }

    [AllowAnonymous]
    [HttpPost("/passwordreset")]
    [EnableRateLimiting(Policies.PasswordResetRateLimit)]
    public async Task<IActionResult> PasswordReset(PasswordResetViewModel model)
    {
        if (!ModelState.IsValid)
            return View(model);

        var user = await userManager.FindByEmailAsync(model.Email);
        if (user is null)
        {
            ModelState.AddModelError(string.Empty, "User with suggested email doesn't exist");
            return View(model);
        }

        await using var transaction = await identityDbContext.Database.BeginTransactionAsync(HttpContext.RequestAborted);
        var result = await userManager.ResetPasswordAsync(user, model.PasswordResetToken, model.Password);
        if (!result.Succeeded)
        {
            foreach (var err in result.Errors)
                ModelState.AddModelError(string.Empty, err.Description);

            return View(model);
        }

        // A pending key may have been read by the old session. Discard it with the password change, preserving active 2FA.
        if (!user.TwoFactorEnabled)
            await identityDbContext.Set<IdentityUserToken<string>>()
                .Where(t => t.UserId == user.Id && t.LoginProvider == "[AspNetUserStore]" && t.Name == "AuthenticatorKey")
                .ExecuteDeleteAsync(HttpContext.RequestAborted);
        await transaction.CommitAsync(HttpContext.RequestAborted);

        return RedirectToAction(nameof(Login));
    }

    [AllowAnonymous]
    [HttpGet("/forgotpassword")]
    public IActionResult ForgotPassword()
    {
        return View(new ForgotPasswordViewModel());
    }

    [AllowAnonymous]
    [HttpPost("/forgotpassword")]
    [EnableRateLimiting(Policies.ForgotPasswordRateLimit)]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model)
    {
        if (!ModelState.IsValid || !await VerifyTurnstileAsync(GetClientIp()))
            return View(model);

        var user = await userManager.FindByEmailAsync(model.Email);
        // Check if user exists and if their email is confirmed before sending a reset link.
        if (user != null)
        {
            var code = await userManager.GeneratePasswordResetTokenAsync(user);
            var callbackUrl = Url.Action(nameof(PasswordReset), "Home",
                new { email = user.Email, code }, Request.Scheme);

            await emailService.ResetPasswordEmail(user.Email!, callbackUrl!);
        }

        model.FormSubmitted = true;
        return View(model);
    }

    private IActionResult RedirectToLocal(string? returnUrl = null)
    {
        if (!string.IsNullOrEmpty(returnUrl) && Url.IsLocalUrl(returnUrl))
            return Redirect(returnUrl);

        return RedirectToAction(nameof(HomePage), "Home");
    }

    [AllowAnonymous]
    [HttpGet("/health")]
    [EnableRateLimiting(Policies.PublicApiRateLimit)]
    public async Task<IActionResult> CheckHealth(CancellationToken cancellationToken)
    {
        var report = await healthCheckService.CheckHealthAsync(cancellationToken);

        var result = new
        {
            status = report.Status == HealthStatus.Healthy ? "UP" : "DOWN",
            timestamp = DateTime.UtcNow,
            description = report.Entries.Values.FirstOrDefault(e => e.Description is not null).Description
        };

        // display page
        var acceptHeader = Request.Headers.Accept.ToString();
        if (acceptHeader.Contains("text/html"))
        {
            var hcvm = new HealthCheckViewModel { Healthy = result.status, Description = result.description ?? "" };

            var view = View("HealthPage", hcvm);
            view.StatusCode = report.Status == HealthStatus.Unhealthy
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status200OK;

            return view;
        }

        // send JSON result
        return report.Status == HealthStatus.Healthy ? Ok(result) : StatusCode(StatusCodes.Status503ServiceUnavailable, result);
    }
}
