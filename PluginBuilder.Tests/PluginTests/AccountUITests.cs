using System.Text;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.Playwright;
using Microsoft.Playwright.Xunit;
using PluginBuilder.Services;
using PluginBuilder.Tests.TestData;
using PluginBuilder.Util.Extensions;
using PluginBuilder.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace PluginBuilder.Tests.PluginTests;

[Collection(nameof(NonParallelizableCollectionDefinition))]
public class AccountUITests(ITestOutputHelper output) : PageTest
{
    private readonly XUnitLogger _log = new("AccountProfileTests", output);

    [Fact]
    public async Task AccountDetailsPostRejectsOversizedRequestBody()
    {
        await using var t = new PlaywrightTester(_log) { Server = { ReuseDatabase = false } };
        await t.StartAsync();

        var email = $"account-limit-{Guid.NewGuid():N}@test.com";
        var userId = await t.Server.CreateFakeUserAsync(email);
        await t.LogIn(email);
        await t.GoToUrl("/account/details");

        const string submitAccountDetails =
            """
            async ([twitter, publicKey, paddingLength]) => {
                const form = document.getElementById("Save").form;
                const formData = new FormData(form);
                formData.set("Settings.Twitter", twitter);
                formData.set("Settings.GPGKey.PublicKey", publicKey);
                if (paddingLength > 0)
                    formData.set("RequestPadding", "x".repeat(paddingLength));

                try {
                    const response = await fetch(form.action, { method: "POST", body: formData });
                    return response.status;
                } catch {
                    return -1;
                }
            }
            """;

        const string savedTwitter = "https://twitter.com/saved";
        var normalStatus = await t.Page!.EvaluateAsync<int>(
            submitAccountDetails,
            new object[] { savedTwitter, GpgTestData.SamplePublicKey, 0 });
        Assert.InRange(normalStatus, 200, 299);

        await using var conn = await t.Server.GetService<DBConnectionFactory>().Open();
        var savedSettings = await conn.GetAccountDetailSettings(userId);
        Assert.Equal(savedTwitter, savedSettings?.Twitter);
        Assert.NotNull(savedSettings?.GPGKey);

        const string rejectedTwitter = "https://twitter.com/should-not-save";
        const int oversizedPaddingLength = PgpKeyViewModel.MaxArmouredPublicKeyLength * 4;
        var oversizedStatus = await t.Page.EvaluateAsync<int>(
            submitAccountDetails,
            new object[] { rejectedTwitter, GpgTestData.SamplePublicKey, oversizedPaddingLength });

        Assert.True(
            oversizedStatus is -1 or 0 or StatusCodes.Status400BadRequest or StatusCodes.Status413PayloadTooLarge,
            $"Oversized account details request returned unexpected HTTP status {oversizedStatus}.");

        var settingsAfterOversizedPost = await conn.GetAccountDetailSettings(userId);
        Assert.Equal(savedTwitter, settingsAfterOversizedPost?.Twitter);

        await t.GoToUrl("/account/details");
        await t.AssertNoError();
    }

    [Fact]
    public async Task SignedReleasePersistsVerifiedProof()
    {
        await using var t = new PlaywrightTester(_log) { Server = { ReuseDatabase = false } };
        await t.StartAsync();
        var page = t.Page!;
        var email = $"signed-release-{Guid.NewGuid():N}@test.com";
        var ownerId = await t.Server.CreateFakeUserAsync(email);
        await t.LogIn(email);
        await t.GoToUrl("/account/details");

        await page.FillAsync("#Settings_GPGKey_PublicKey", "This is not a GPG key at all!");
        await page.ClickAsync("#Save");
        await Expect(page.Locator(".alert-warning")).ToContainTextAsync("GPG Key is not valid");

        var (keyPair, publicKey) = GpgTestData.CreateSigningKey();
        await page.FillAsync("#Settings_GPGKey_PublicKey", publicKey);
        await page.ClickAsync("#Save");
        await Expect(page.Locator(".alert-success")).ToContainTextAsync("Account details updated successfully");

        var pluginSlug = "cb-a-" + PlaywrightTester.GetRandomUInt256()[..8];
        var build = await t.Server.CreatePublishedPluginAsync(ownerId, pluginSlug);
        var buildPath = $"/plugins/{pluginSlug}/builds/{build.BuildId}";
        await t.GoToUrl(buildPath);
        await Expect(page.Locator("button:text-is('Sign and Release')")).Not.ToBeVisibleAsync();
        await Expect(page.Locator("button:text-is('Release')")).ToBeVisibleAsync();

        await page.ClickAsync("#StoreNav-Settings");
        var check = page.Locator("#RequireGPGSignatureForRelease");
        await Expect(check).Not.ToBeCheckedAsync();
        await check.CheckAsync();
        await page.FillAsync("#Description", "Test plugin");
        await page.FillAsync("#GitRepository", ServerTester.RepoUrl);
        await page.ClickAsync("button:has-text('Update')");
        await Expect(page.Locator(".alert-success")).ToContainTextAsync("Settings updated successfully");
        await Expect(check).ToBeCheckedAsync();

        await t.GoToUrl(buildPath);
        await Expect(page.Locator("button:text-is('Release')")).Not.ToBeVisibleAsync();
        var signAndRelease = page.Locator("button:text-is('Sign and Release')");
        var signatureFile = page.Locator("input[name='signatureFile']");
        var verifyAndRelease = page.Locator("button:text-is('Verify & Release')");

        await signAndRelease.ClickAsync();
        await signatureFile.SetInputFilesAsync(new FilePayload
        {
            Name = "invalid.asc",
            MimeType = "application/pgp-signature",
            Buffer = "-----BEGIN PGP SIGNATURE-----\nnot a real signature\n-----END PGP SIGNATURE-----\n"u8.ToArray()
        });
        await verifyAndRelease.ClickAsync();
        await Expect(page.Locator(".alert-warning")).ToBeVisibleAsync();

        await signAndRelease.ClickAsync();
        var manifestHash = await page.Locator("#manifestHash").InputValueAsync();
        Assert.Matches("^[0-9a-f]{64}$", manifestHash);
        await signatureFile.SetInputFilesAsync(new FilePayload
        {
            Name = "manifest.txt.asc",
            MimeType = "application/pgp-signature",
            Buffer = GpgTestData.SignDetached(keyPair, Encoding.UTF8.GetBytes(manifestHash), armored: true)
        });
        await verifyAndRelease.ClickAsync();
        await Expect(page.Locator("button:text-is('Revert release')")).ToBeVisibleAsync();

        await using var observer = await t.Server.GetService<DBConnectionFactory>().Open();
        var release = await observer.QuerySingleAsync<(bool PreRelease, string? SignerFingerprint)>(
            "SELECT pre_release, signatureproof->>'fingerprint' FROM versions WHERE plugin_slug = @pluginSlug AND build_id = @buildId",
            new { pluginSlug, buildId = build.BuildId });
        Assert.False(release.PreRelease);
        Assert.Equal(Convert.ToHexString(keyPair.PublicKey.GetFingerprint()), release.SignerFingerprint);
    }
}
