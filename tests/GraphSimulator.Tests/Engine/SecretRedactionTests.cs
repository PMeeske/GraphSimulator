using System.Text.Json.Nodes;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Tests.Engine;

/// <summary>What the request trace keeps out of its file: values under names that say "credential".</summary>
public sealed class SecretRedactionTests
{
    [Theory]
    [InlineData("Authorization")]
    [InlineData("Proxy-Authorization")]
    [InlineData("x-api-key")]
    [InlineData("Ocp-Apim-Subscription-Key")]
    [InlineData("api_key")]
    [InlineData("apiKey")]
    [InlineData("AccessToken")]
    [InlineData("refresh_token")]
    [InlineData("client_secret")]
    [InlineData("secretText")]
    [InlineData("password")]
    [InlineData("client_assertion")]
    [InlineData("connectionString")]
    [InlineData("keys")]
    [InlineData("key1")]
    [InlineData("primaryKey2")]
    [InlineData("keyCredentials")]
    [InlineData("passwordCredentials")]
    public void IsSecretName_NamesThatCarryACredential(string name) => Assert.True(SecretRedaction.IsSecretName(name));

    [Theory]
    [InlineData("token_endpoint")]
    [InlineData("id_token_signing_alg_values_supported")]
    [InlineData("keyManagedBy")]
    [InlineData("keyName")]
    [InlineData("keyId")]
    [InlineData("authorization_endpoint")]
    [InlineData("device_authorization_endpoint")]
    [InlineData("authorizationSource")]
    [InlineData("credentialType")]
    [InlineData("keywordsRemaining")]
    [InlineData("$skiptoken")]
    [InlineData("continuationToken")]
    [InlineData("publicKey")]
    [InlineData("user-agent")]
    [InlineData("x-ms-client-request-id")]
    [InlineData("api-version")]
    [InlineData("displayName")]
    public void IsSecretName_NamesThatOnlyLookAlike(string name) => Assert.False(SecretRedaction.IsSecretName(name));

    [Fact]
    public void Body_ReplacesAConnectionsApiKey_AndKeepsTheRest()
    {
        // What a Power Platform client sends to create a connection (PUT .../apis/{connector}/connections/{id}).
        const string body = """{"properties":{"displayName":"Sample bridge","connectionParameters":{"api_key":"k-0123456789abcdef"}}}""";

        var written = SecretRedaction.Body(body)!;

        Assert.DoesNotContain("k-0123456789abcdef", written, StringComparison.Ordinal);
        var properties = JsonNode.Parse(written)!["properties"]!;
        Assert.Equal(SecretRedaction.Marker, properties["connectionParameters"]!["api_key"]!.GetValue<string>());
        Assert.Equal("Sample bridge", properties["displayName"]!.GetValue<string>());
    }

    [Fact]
    public void Body_ReplacesATokenInABody_APasswordProfile_AndListedKeys()
    {
        const string body = """
            {"AccessToken":"eyJhbGciOi.payload.sig","passwordProfile":{"forceChangePasswordNextSignIn":false,"password":"Hunter2!"},
             "keys":["first-key","second-key"],"value":[{"keyName":"key1","secretText":"s3cr3t"}]}
            """;

        var written = SecretRedaction.Body(body)!;

        foreach (var secret in new[] { "eyJhbGciOi.payload.sig", "Hunter2!", "first-key", "second-key", "s3cr3t" })
        {
            Assert.DoesNotContain(secret, written, StringComparison.Ordinal);
        }

        var json = JsonNode.Parse(written)!;
        Assert.False(json["passwordProfile"]!["forceChangePasswordNextSignIn"]!.GetValue<bool>());
        Assert.Equal("key1", json["value"]![0]!["keyName"]!.GetValue<string>());
        Assert.Equal(2, json["keys"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("""{"displayName":"Megan Bowen","mail":"megan@contoso.com"}""")]
    [InlineData("""{"properties":{"connectionParameters":{"api_key":{"type":"securestring"},"token":{"type":"connection"}}}}""")]
    [InlineData("""{"token_endpoint":"https://login.microsoftonline.com/t/oauth2/v2.0/token","keyManagedBy":"Microsoft"}""")]
    [InlineData("""{"authorization_endpoint":"https://login.microsoftonline.com/t/oauth2/v2.0/authorize","device_authorization_endpoint":"https://login.microsoftonline.com/t/oauth2/v2.0/devicecode"}""")]
    [InlineData("""{"value":[{"subscriptionId":"9f1c2d3e","authorizationSource":"RoleBased","state":"Enabled"}]}""")]
    [InlineData("plain text")]
    [InlineData("")]
    public void Body_WithoutASecretValue_IsReturnedAsItWas(string body) => Assert.Same(body, SecretRedaction.Body(body));

    [Fact]
    public void Body_ReplacesTheValueBelowASecretName_AndKeepsWhatDescribesIt()
    {
        // An Azure listKeys answer and an application's credentials: the secret is the "value" (or "key") of an entry.
        const string body = """
            {"keys":[{"keyName":"key1","value":"c3RvcmFnZS1rZXktMQ==","permissions":"FULL"}],
             "passwordCredentials":[{"keyId":"7a1c","displayName":"ci","secretText":"s3cr3t","hint":"s3c"}],
             "keyCredentials":[{"keyId":"9b2d","type":"AsymmetricX509Cert","key":"MIIC8DCCAdig"}],
             "key1":"cognitive-key-1","value":"stays"}
            """;

        var written = SecretRedaction.Body(body)!;

        foreach (var secret in new[] { "c3RvcmFnZS1rZXktMQ==", "s3cr3t", "MIIC8DCCAdig", "cognitive-key-1" })
        {
            Assert.DoesNotContain(secret, written, StringComparison.Ordinal);
        }

        var json = JsonNode.Parse(written)!;
        Assert.Equal("key1", json["keys"]![0]!["keyName"]!.GetValue<string>());
        Assert.Equal("FULL", json["keys"]![0]!["permissions"]!.GetValue<string>());
        Assert.Equal("ci", json["passwordCredentials"]![0]!["displayName"]!.GetValue<string>());
        Assert.Equal("AsymmetricX509Cert", json["keyCredentials"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("stays", json["value"]!.GetValue<string>());
    }

    [Fact]
    public void Body_WhenTheUrlPathNamesASecret_ReplacesItsValue()
    {
        // Key Vault answers GET /secrets/{name} with the secret as "value"; no property name says so, the path does.
        const string body = """{"value":"Sup3rS3cret","id":"https://kv.vault.azure.net/secrets/db/1","attributes":{"enabled":true}}""";

        var written = SecretRedaction.Body(body, new Uri("https://kv.vault.azure.net/secrets/db?api-version=7.4"))!;

        Assert.DoesNotContain("Sup3rS3cret", written, StringComparison.Ordinal);
        var json = JsonNode.Parse(written)!;
        Assert.Equal(SecretRedaction.Marker, json["value"]!.GetValue<string>());
        Assert.Equal("https://kv.vault.azure.net/secrets/db/1", json["id"]!.GetValue<string>());
        Assert.True(json["attributes"]!["enabled"]!.GetValue<bool>());

        // The same body from any other route is no secret, and a list on such a route keeps its entries' other fields.
        Assert.Same(body, SecretRedaction.Body(body, new Uri("https://graph.microsoft.com/v1.0/me/extensions/x")));
        var list = SecretRedaction.Body("""{"value":[{"id":"a","value":"one"},{"id":"b","value":"two"}]}""", new Uri("https://kv.vault.azure.net/secrets"))!;
        Assert.Equal("a", JsonNode.Parse(list)!["value"]![0]!["id"]!.GetValue<string>());
        Assert.DoesNotContain("one", list, StringComparison.Ordinal);
    }

    [Fact]
    public void Body_Null_StaysNull() => Assert.Null(SecretRedaction.Body(null));

    [Fact]
    public void Body_Form_ReplacesSecretFieldsOnly()
    {
        var written = SecretRedaction.Body("grant_type=password&username=megan%40contoso.com&password=p%40ss&client_secret=abc&scope=User.Read")!;

        Assert.Equal($"grant_type=password&username=megan%40contoso.com&password={SecretRedaction.Marker}&client_secret={SecretRedaction.Marker}&scope=User.Read", written);
    }

    [Theory]
    [InlineData("--batch_1\r\nContent-Type: application/json\r\n\r\n{\"api_key\":\"abc123\",\"name\":\"n\"}\r\n--batch_1--")]
    [InlineData("{\"name\":\"n\",\"api_key\":\"abc123\",\"cut off")]
    public void Body_ThatIsNotOneJsonDocument_ReplacesThePairsItFinds(string body)
    {
        var written = SecretRedaction.Body(body)!;

        Assert.DoesNotContain("abc123", written, StringComparison.Ordinal);
        Assert.Contains($"\"api_key\":\"{SecretRedaction.Marker}\"", written, StringComparison.Ordinal);
        Assert.Contains("\"name\":\"n\"", written, StringComparison.Ordinal);
    }

    [Fact]
    public void Url_ReplacesASasSignature_AndKeepsPagingTokens()
    {
        var sas = new Uri("https://contoso.blob.core.windows.net/exports/solution.zip?sv=2025-01-05&sig=AbC%2Fdef%3D&se=2026-12-05");
        Assert.Equal($"https://contoso.blob.core.windows.net/exports/solution.zip?sv=2025-01-05&sig={SecretRedaction.UrlMarker}&se=2026-12-05", SecretRedaction.Url(sas));

        var paged = new Uri("https://graph.microsoft.com/v1.0/users?$select=id&$skiptoken=X%27445370&api-version=1");
        Assert.Equal(paged.ToString(), SecretRedaction.Url(paged));

        var plain = new Uri("https://graph.microsoft.com/v1.0/me");
        Assert.Equal(plain.ToString(), SecretRedaction.Url(plain));
    }
}
