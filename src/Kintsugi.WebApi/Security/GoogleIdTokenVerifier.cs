using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Kintsugi.WebApi.Security;

/// <summary>What a verified ID token says about its caller.</summary>
public sealed record VerifiedIdToken(string? Email, bool EmailVerified);

/// <summary>Verifies a bearer ID token for one audience; null when it does not verify, for any reason.</summary>
public interface IIdTokenVerifier
{
    Task<VerifiedIdToken?> VerifyAsync(string token, string audience, CancellationToken cancellationToken);
}

/// <summary>
/// Verifies a Google-signed ID token (IP-1011): signature against Google's published keys, issuer exactly
/// <see cref="Issuer"/>, the audience given, and a current lifetime. The equivalent of Google's own
/// <c>GoogleJsonWebSignature</c>, built from the IdentityModel libraries the OIDC sign-in already brings in, so no new
/// dependency, and testable with a local key through <see cref="IConfigurationManager{T}"/>.
/// </summary>
/// <remarks>
/// <para>
/// This proves only that Google signed a token for this audience. Any Google account can mint one, so who the caller
/// is — <c>email</c>, <c>email_verified</c>, and the allowlist — is the filter's decision
/// (<c>RequireIntegrationCallerAttribute</c>), not this class's.
/// </para>
/// <para>
/// RS256 only, and an unsigned or differently signed token fails. Google's keys are cached by the configuration manager
/// (and refreshed when a token names a key it does not hold, which is how a key rotation is picked up). The token is
/// never logged; a failure is just null.
/// </para>
/// </remarks>
public sealed class GoogleIdTokenVerifier : IIdTokenVerifier
{
    public const string Issuer = "https://accounts.google.com";
    public const string DiscoveryUrl = "https://accounts.google.com/.well-known/openid-configuration";

    /// <summary>Far longer than any real ID token, and a bound on what an anonymous caller can make this parse.</summary>
    public const int MaxTokenLength = 8192;

    private readonly IConfigurationManager<OpenIdConnectConfiguration> _configuration;
    private readonly JsonWebTokenHandler _handler = new();

    public GoogleIdTokenVerifier(IConfigurationManager<OpenIdConnectConfiguration> configuration)
    {
        _configuration = configuration;
    }

    public static IConfigurationManager<OpenIdConnectConfiguration> GoogleKeys() =>
        new ConfigurationManager<OpenIdConnectConfiguration>(
            DiscoveryUrl, new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever { RequireHttps = true });

    public async Task<VerifiedIdToken?> VerifyAsync(string token, string audience, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > MaxTokenLength || string.IsNullOrWhiteSpace(audience))
        {
            return null;
        }

        OpenIdConnectConfiguration google;
        try
        {
            google = await _configuration.GetConfigurationAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Google's keys could not be fetched: nothing can be verified, so nothing is.
            return null;
        }

        var result = await _handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = Issuer,
            ValidAudience = audience,
            IssuerSigningKeys = google.SigningKeys,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
        });

        if (!result.IsValid)
        {
            if (result.Exception is SecurityTokenSignatureKeyNotFoundException)
            {
                _configuration.RequestRefresh();
            }

            return null;
        }

        var email = result.Claims.TryGetValue("email", out var e) ? e as string : null;
        var verified = result.Claims.TryGetValue("email_verified", out var v)
            && (v is true || (v is string s && string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)));
        return new VerifiedIdToken(email, verified);
    }
}
