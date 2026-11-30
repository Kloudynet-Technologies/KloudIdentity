using System.Net;
using KN.KI.LogAggregator.Library.Abstractions;
using KN.KloudIdentity.Mapper;
using KN.KloudIdentity.Mapper.Common.Encryption;
using KN.KloudIdentity.Mapper.Common.Exceptions;
using KN.KloudIdentity.Mapper.Domain;
using KN.KloudIdentity.Mapper.Domain.Application;
using KN.KloudIdentity.Mapper.Domain.Authentication;
using KN.KloudIdentity.Mapper.Domain.Mapping;
using KN.KloudIdentity.Mapper.Infrastructure.ExternalAPICalls.Abstractions;
using KN.KloudIdentity.Mapper.MapperCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.SCIM;
using Microsoft.SCIM.WebHostSample;
using Moq;
using Newtonsoft.Json.Linq;

namespace KN.KloudIdentity.MapperTests.MapperCore.PNB;

/// <summary>
/// The Kiosk API only has "get all users"; the user is found client-side by <c>login</c>.
/// </summary>
public class ASNBKioskGetUserTests
{
    private const string AppId = "pnbasnbkioskprod";
    private const string EncryptionKey = "TestEncryptKey00"; // AES-128
    private const string SecretRef = "test-secret-ref";
    private const string GetAllEndpoint =
        "https://kiosk-dev.myasnb.com.my/ASNBAPI4/api/services/app/KMSUser/GetAllKMSUser";

    private const string AuthOk =
        "{\"result\":{\"accessToken\":\"jwt\"},\"success\":true,\"error\":null}";

    // Shape taken from the real GetAllKMSUser response: users under result.kmsUserList
    private const string UserList = """
        {"result":{"kmsUserList":[
          {"name":"Administrator","login":"admin","groupID":1},
          {"name":"Anisah Ab Rashid","login":"anisahar","email":"anisahar@pnb.com.my","groupID":34},
          {"name":"Stalin Xavier","login":"Stalin.Xavier","groupID":1},
          {"name":"test","login":"test","groupID":null},
          {"name":"test2","login":"test","groupID":null}
        ],"responseCode":0,"msg":"SUCCESS"},"targetUrl":null,"success":true,"error":null,"__abp":true}
        """;

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> listResponse) : HttpMessageHandler
    {
        public int ListCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/TokenAuth/Authenticate", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AuthOk) });

            ListCalls++;
            return Task.FromResult(listResponse(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(body) };

    private static AppConfig BuildAppConfig()
    {
        var iv = Convert.ToBase64String(new byte[16]);
        return new AppConfig
        {
            AppId = AppId,
            AuthenticationDetails = default!,
            AuthenticationFlow = new AuthenticationFlow
            {
                AppId = AppId,
                Steps =
                [
                    new AuthenticationFlowStep
                    {
                        StepTitle = "ASNB Basic Auth",
                        StepOrder = 1,
                        AuthenticationMethod = AuthenticationMethods.Basic,
                        IsRequired = true,
                        OnFailureAction = AuthOnFailureAction.None,
                        AuthenticationDetails = JObject.FromObject(new BasicAuthentication
                        {
                            Username = "admin",
                            AuthHeaderName = "Bearer",
                            KeyVaultReference = SecretRef,
                            EncryptedData = new EncryptedData { IV = iv }
                        })
                    }
                ]
            },
            // The auth URL is derived from the User GET endpoint
            Actions =
            [
                new Mapper.Domain.Application.Action
                {
                    AppId = AppId,
                    ActionName = ActionNames.GET,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = [GetStep()]
                }
            ]
        };
    }

    private static ActionStep GetStep(string endpoint = GetAllEndpoint) => new()
    {
        StepOrder = 1,
        HttpVerb = HttpVerbs.GET,
        EndPoint = endpoint
    };

    private static ASNBKioskIntegration CreateSut(RoutingHandler handler)
    {
        var iv = Convert.ToBase64String(new byte[16]);
        var secretManager = new Mock<ISecretManager>();
        secretManager.Setup(x => x.GetSecretAsync(SecretRef))
            .ReturnsAsync(EncryptionHelper.Encrypt("123qwe", EncryptionKey, iv));

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));

        var options = new Mock<IOptions<AppSettings>>();
        options.Setup(x => x.Value).Returns(new AppSettings { EncryptionKey = EncryptionKey });

        return new ASNBKioskIntegration(
            new Mock<IAuthContext>().Object,
            factory.Object,
            new Mock<IConfiguration>().Object,
            new Mock<IKloudIdentityLogger>().Object,
            options.Object,
            secretManager.Object);
    }

    [Fact]
    public async Task GetAsync_ReturnsUser_WhenLoginMatches()
    {
        var handler = new RoutingHandler(_ => Json(UserList));
        var sut = CreateSut(handler);

        var user = await sut.GetAsync("anisahar", BuildAppConfig(), GetStep(), "corr-1");

        Assert.Equal("anisahar", user.Identifier);
        Assert.Equal("anisahar", user.UserName);
        Assert.Equal(1, handler.ListCalls);
    }

    [Fact]
    public async Task GetAsync_MatchesIgnoringCase_AndReturnsTheStoredLogin()
    {
        var sut = CreateSut(new RoutingHandler(_ => Json(UserList)));

        var user = await sut.GetAsync("stalin.xavier", BuildAppConfig(), GetStep(), "corr-1");

        Assert.Equal("Stalin.Xavier", user.Identifier);
        Assert.Equal("Stalin.Xavier", user.UserName);
    }

    [Fact]
    public async Task GetAsync_ThrowsNotFound_WhenNoLoginMatches()
    {
        var sut = CreateSut(new RoutingHandler(_ => Json(UserList)));

        var ex = await Assert.ThrowsAsync<NotFoundException>(
            () => sut.GetAsync("nobody", BuildAppConfig(), GetStep(), "corr-1"));

        Assert.Contains("nobody", ex.Message);
    }

    [Fact]
    public async Task GetAsync_DoesNotMatchOnName_OnlyOnLogin()
    {
        var sut = CreateSut(new RoutingHandler(_ => Json(UserList)));

        // "Anisah Ab Rashid" is the display name of anisahar, not a login
        await Assert.ThrowsAsync<NotFoundException>(
            () => sut.GetAsync("Anisah Ab Rashid", BuildAppConfig(), GetStep(), "corr-1"));
    }

    [Fact]
    public async Task GetAsync_UsesFirstUser_WhenLoginIsDuplicated()
    {
        var sut = CreateSut(new RoutingHandler(_ => Json(UserList)));

        var user = await sut.GetAsync("test", BuildAppConfig(), GetStep(), "corr-1");

        Assert.Equal("test", user.UserName);
    }

    [Fact]
    public async Task GetAsync_Throws_WhenResponseHasNoUserList()
    {
        var sut = CreateSut(new RoutingHandler(_ => Json("{\"result\":{},\"success\":true}")));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.GetAsync("anisahar", BuildAppConfig(), GetStep(), "corr-1"));

        Assert.Contains("kmsUserList", ex.Message);
    }

    [Fact]
    public async Task GetAsync_Throws_WhenApiReportsFailure()
    {
        var sut = CreateSut(new RoutingHandler(_ => Json("{\"result\":null,\"success\":false,\"error\":{\"message\":\"boom\"}}")));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => sut.GetAsync("anisahar", BuildAppConfig(), GetStep(), "corr-1"));
    }

    [Fact]
    public async Task GetAsync_Throws_WhenHttpStatusIsNotSuccess()
    {
        var sut = CreateSut(new RoutingHandler(_ => Json("{}", HttpStatusCode.InternalServerError)));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => sut.GetAsync("anisahar", BuildAppConfig(), GetStep(), "corr-1"));
    }

    [Fact]
    public async Task GetAsync_Throws_WhenIdentifierIsEmpty()
    {
        var sut = CreateSut(new RoutingHandler(_ => Json(UserList)));

        await Assert.ThrowsAsync<ArgumentException>(
            () => sut.GetAsync(" ", BuildAppConfig(), GetStep(), "corr-1"));
    }

    // ---- Entra's "does the user exist?" filter query ----

    private static (NonSCIMUserProvider provider, Mock<IGetResourceV2> getUser) CreateProvider(
        string mappedIntegration)
    {
        var getUser = new Mock<IGetResourceV2>();

        var settings = new AppSettings();
        if (mappedIntegration != null)
            settings.IntegrationMappings.AppIdToIntegration[AppId] = mappedIntegration;

        var options = new Mock<IOptionsSnapshot<AppSettings>>();
        options.Setup(x => x.Value).Returns(settings);

        var provider = new NonSCIMUserProvider(
            new Mock<ICreateResourceV2>().Object,
            new Mock<IDeleteResourceV2>().Object,
            new Mock<IReplaceResourceV2>().Object,
            new Mock<IUpdateResourceV2>().Object,
            getUser.Object,
            options.Object);

        return (provider, getUser);
    }

    private static QueryParameters Query(string attribute, string value, ComparisonOperator op = ComparisonOperator.Equals) =>
        new(
            SchemaIdentifiers.Core2EnterpriseUser,
            "/Users",
            new IFilter[] { new Filter(attribute, op, value) },
            Array.Empty<string>(),
            Array.Empty<string>());

    [Fact]
    public async Task QueryAsync_ReturnsTheUser_ForKioskApp_WhenUserExists()
    {
        var (provider, getUser) = CreateProvider(nameof(ASNBKioskIntegration));
        var existing = new Core2EnterpriseUser { Identifier = "anisahar", UserName = "anisahar" };
        getUser.Setup(x => x.GetAsync("anisahar", AppId, "corr-1")).ReturnsAsync(existing);

        var result = await provider.QueryAsync(Query("userName", "anisahar"), "corr-1", AppId);

        var found = Assert.Single(result);
        Assert.Equal("anisahar", found.Identifier);
    }

    [Fact]
    public async Task QueryAsync_ReturnsEmpty_ForKioskApp_WhenUserDoesNotExist()
    {
        var (provider, getUser) = CreateProvider(nameof(ASNBKioskIntegration));
        getUser.Setup(x => x.GetAsync("new.user", AppId, "corr-1")).ThrowsAsync(new NotFoundException("nope"));

        var result = await provider.QueryAsync(Query("userName", "new.user"), "corr-1", AppId);

        Assert.Empty(result);
    }

    [Fact]
    public async Task QueryAsync_DoesNotLookUpExternalIdFilter_BecauseItIsAnEntraObjectId()
    {
        var (provider, getUser) = CreateProvider(nameof(ASNBKioskIntegration));

        var result = await provider.QueryAsync(
            Query("externalId", "0a1b2c3d-1111-2222-3333-444455556666"), "corr-1", AppId);

        Assert.Empty(result);
        getUser.Verify(x => x.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task QueryAsync_PropagatesOtherErrors_ForKioskApp()
    {
        var (provider, getUser) = CreateProvider(nameof(ASNBKioskIntegration));
        getUser.Setup(x => x.GetAsync(It.IsAny<string>(), AppId, It.IsAny<string>()))
            .ThrowsAsync(new HttpRequestException("kiosk down"));

        // A target outage must not look like "user not found" (that would trigger a create).
        await Assert.ThrowsAsync<HttpRequestException>(
            () => provider.QueryAsync(Query("userName", "anisahar"), "corr-1", AppId));
    }

    [Theory]
    [InlineData("RESTIntegrationV4")]
    [InlineData(null)] // app has no explicit mapping
    public async Task QueryAsync_KeepsReturningEmpty_ForNonKioskApps(string mappedIntegration)
    {
        var (provider, getUser) = CreateProvider(mappedIntegration);

        var result = await provider.QueryAsync(Query("userName", "anisahar"), "corr-1", AppId);

        Assert.Empty(result);
        getUser.Verify(x => x.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task QueryAsync_DoesNotLookUp_ForUnsupportedFilters()
    {
        var (provider, getUser) = CreateProvider(nameof(ASNBKioskIntegration));

        var result = await provider.QueryAsync(Query("active", "true"), "corr-1", AppId);

        Assert.Empty(result);
        getUser.Verify(x => x.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }
}

/// <summary>
/// A PATCH carries only changed attributes, so on update the payload has no login: it is taken from the Identifier.
/// </summary>
public class ASNBKioskLoginPayloadTests
{
    private static ASNBKioskIntegration CreateSut()
    {
        var options = new Mock<IOptions<AppSettings>>();
        options.Setup(x => x.Value).Returns(new AppSettings());

        return new ASNBKioskIntegration(
            new Mock<IAuthContext>().Object,
            new Mock<IHttpClientFactory>().Object,
            new Mock<IConfiguration>().Object,
            new Mock<IKloudIdentityLogger>().Object,
            options.Object,
            new Mock<ISecretManager>().Object);
    }

    private static AttributeSchema ConstantLogin(string value) => new()
    {
        DestinationField = "urn:kn:ki:schema:login",
        MappingType = MappingTypes.Constant,
        SourceValue = value
    };

    private static async Task<JObject> MapAsync(IList<AttributeSchema> schema, Core2EnterpriseUser user) =>
        (JObject)await CreateSut().MapAndPreparePayloadAsync(schema, user);

    [Fact]
    public async Task Update_UsesIdentifierAsLogin_WhenPatchHasNoUserName()
    {
        // What UpdateUserV4 builds: Identifier from the route, UserName empty
        var user = new Core2EnterpriseUser { Identifier = "anisahar" };

        var payload = await MapAsync([], user);

        Assert.Equal("anisahar", (string?)payload["login"]);
    }

    [Fact]
    public async Task Update_FillsAnEmptyMappedLogin_FromTheIdentifier()
    {
        var user = new Core2EnterpriseUser { Identifier = "anisahar" };

        var payload = await MapAsync([ConstantLogin("")], user);

        Assert.Equal("anisahar", (string?)payload["login"]);
    }

    [Fact]
    public async Task Update_KeepsAMappedLogin()
    {
        var user = new Core2EnterpriseUser { Identifier = "anisahar" };

        var payload = await MapAsync([ConstantLogin("mapped.login")], user);

        Assert.Equal("mapped.login", (string?)payload["login"]);
    }

    [Fact]
    public async Task Create_DoesNotUseTheIdentifierPlaceholder_AsLogin()
    {
        // NonSCIMUserProvider sets a placeholder GUID as Identifier before creating; UserName is always set
        var user = new Core2EnterpriseUser
        {
            Identifier = "f6793165-0b0a-4cd1-a095-9f06e18e9064",
            UserName = "new.user"
        };

        var payload = await MapAsync([], user);

        Assert.Null(payload["login"]);
    }

    [Fact]
    public async Task NoIdentifierAndNoUserName_AddsNothing()
    {
        var payload = await MapAsync([], new Core2EnterpriseUser());

        Assert.Null(payload["login"]);
    }
}
