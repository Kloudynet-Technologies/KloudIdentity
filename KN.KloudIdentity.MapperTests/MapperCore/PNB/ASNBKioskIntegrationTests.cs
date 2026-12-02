using System.Net;
using System.Security.Authentication;
using KN.KI.LogAggregator.Library.Abstractions;
using KN.KloudIdentity.Mapper;
using KN.KloudIdentity.Mapper.Common.Encryption;
using KN.KloudIdentity.Mapper.Domain;
using KN.KloudIdentity.Mapper.Domain.Application;
using KN.KloudIdentity.Mapper.Domain.Authentication;
using KN.KloudIdentity.Mapper.Domain.Mapping;
using KN.KloudIdentity.Mapper.Infrastructure.ExternalAPICalls.Abstractions;
using KN.KloudIdentity.Mapper.MapperCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.SCIM;
using Moq;
using Moq.Protected;
using Newtonsoft.Json.Linq;

namespace KN.KloudIdentity.MapperTests.MapperCore.PNB;

public class ASNBKioskIntegrationTests
{
    private const string TestAppId = "test-asnb-app-id";
    private const string TestGetEndpoint = "https://kiosk-dev.myasnb.com.my/ASNBAPI4/api/services/app/KMSUser/GetAllKMSUser";
    private const string TestEncryptionKey = "TestEncryptKey00"; // 16 bytes — AES-128
    private const string TestSecretRef = "test-secret-ref";
    private const string TestUsername = "admin";
    private const string TestPassword = "123qwe";

    private readonly Mock<IAuthContext> _mockAuthContext = new();
    private readonly Mock<IKloudIdentityLogger> _mockLogger = new();
    private readonly Mock<IConfiguration> _mockConfiguration = new();
    private readonly Mock<ISecretManager> _mockSecretManager = new();

    // Produces an encrypted password + IV pair so tests can wire up matching AppConfig + SecretManager
    private (string encryptedPassword, string iv) EncryptTestPassword()
    {
        var iv = Convert.ToBase64String(new byte[16]);
        var encrypted = EncryptionHelper.Encrypt(TestPassword, TestEncryptionKey, iv);
        return (encrypted, iv);
    }

    private AppConfig BuildValidAppConfig(string getEndpoint = TestGetEndpoint)
    {
        var (_, iv) = EncryptTestPassword();

        return new AppConfig
        {
            AppId = TestAppId,
            AuthenticationDetails = default!,
            AuthenticationFlow = new AuthenticationFlow
            {
                AppId = TestAppId,
                Steps = new List<AuthenticationFlowStep>
                {
                    new AuthenticationFlowStep
                    {
                        StepTitle = "ASNB Basic Auth",
                        StepOrder = 1,
                        AuthenticationMethod = AuthenticationMethods.Basic,
                        IsRequired = true,
                        OnFailureAction = AuthOnFailureAction.None,
                        AuthenticationDetails = JObject.FromObject(new BasicAuthentication
                        {
                            Username = TestUsername,
                            AuthHeaderName = "Bearer",
                            KeyVaultReference = TestSecretRef,
                            EncryptedData = new EncryptedData { IV = iv }
                        })
                    }
                }
            },
            Actions = new List<Mapper.Domain.Application.Action>
            {
                new Mapper.Domain.Application.Action
                {
                    AppId = TestAppId,
                    ActionName = ActionNames.GET,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep>
                    {
                        new ActionStep
                        {
                            StepOrder = 1,
                            HttpVerb = HttpVerbs.GET,
                            EndPoint = getEndpoint
                        }
                    }
                }
            }
        };
    }

    private ASNBKioskIntegration CreateSut(HttpResponseMessage asnbAuthResponse)
    {
        var (encryptedPassword, _) = EncryptTestPassword();

        _mockSecretManager
            .Setup(x => x.GetSecretAsync(TestSecretRef))
            .ReturnsAsync(encryptedPassword);

        var handler = new Mock<HttpMessageHandler>();
        handler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(asnbAuthResponse);

        var httpClient = new HttpClient(handler.Object);
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory
            .Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(httpClient);

        var mockOptions = new Mock<IOptions<AppSettings>>();
        mockOptions.Setup(x => x.Value).Returns(new AppSettings { EncryptionKey = TestEncryptionKey });

        return new ASNBKioskIntegration(
            _mockAuthContext.Object,
            mockHttpClientFactory.Object,
            _mockConfiguration.Object,
            _mockLogger.Object,
            mockOptions.Object,
            _mockSecretManager.Object);
    }

    private static HttpResponseMessage AsnbSuccessResponse(string accessToken = "test-jwt-token") =>
        new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"{{\"result\":{{\"accessToken\":\"{accessToken}\",\"expireInSeconds\":86400,\"userId\":1}}," +
                $"\"targetUrl\":null,\"success\":true,\"error\":null,\"__abp\":true}}")
        };

    // Happy path — valid credentials produce a JWT dictionary entry
    [Fact]
    public async Task GetAuthenticationAsync_ReturnsJwt_WhenCredentialsAreValid()
    {
        // Arrange
        var sut = CreateSut(AsnbSuccessResponse("test-jwt-token"));
        var appConfig = BuildValidAppConfig();

        // Act
        Dictionary<int, string> result = await sut.GetAuthenticationAsync(appConfig);

        // Assert
        Assert.True(result.ContainsKey(1));
        Assert.Equal("test-jwt-token", result[1]);
    }

    // ASNB returns success:false — must throw with the API error message
    [Fact]
    public async Task GetAuthenticationAsync_Throws_WhenSuccessIsFalse()
    {
        // Arrange
        var failResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"success\":false,\"error\":\"Invalid credentials\",\"result\":null}")
        };
        var sut = CreateSut(failResponse);
        var appConfig = BuildValidAppConfig();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<AuthenticationException>(
            () => sut.GetAuthenticationAsync(appConfig));
        Assert.Contains("ASNB Kiosk authentication failed", ex.Message);
    }

    // ASNB returns success:true but no accessToken — must throw
    [Fact]
    public async Task GetAuthenticationAsync_Throws_WhenAccessTokenMissing()
    {
        // Arrange
        var noTokenResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"success\":true,\"result\":{}}")
        };
        var sut = CreateSut(noTokenResponse);
        var appConfig = BuildValidAppConfig();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<AuthenticationException>(
            () => sut.GetAuthenticationAsync(appConfig));
        Assert.Contains("missing accessToken", ex.Message);
    }

    // No GET User action in appConfig.Actions — cannot derive auth URL
    [Fact]
    public async Task GetAuthenticationAsync_Throws_WhenNoGetActionConfigured()
    {
        // Arrange
        var sut = CreateSut(AsnbSuccessResponse());
        var appConfig = BuildValidAppConfig() with
        {
            Actions = new List<Mapper.Domain.Application.Action>()
        };

        // Act & Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.GetAuthenticationAsync(appConfig));
        Assert.Contains("No User action step endpoint", ex.Message);
    }

    //AuthenticationFlow has no Basic step — must throw before any HTTP call
    [Fact]
    public async Task GetAuthenticationAsync_Throws_WhenNoBasicStepInFlow()
    {
        // Arrange
        var sut = CreateSut(AsnbSuccessResponse());
        var appConfig = BuildValidAppConfig() with
        {
            AuthenticationFlow = new AuthenticationFlow
            {
                Steps = new List<AuthenticationFlowStep>
                {
                    new AuthenticationFlowStep
                    {
                        StepTitle = "Bearer Only",
                        StepOrder = 1,
                        AuthenticationMethod = AuthenticationMethods.Bearer,
                        IsRequired = true,
                        OnFailureAction = AuthOnFailureAction.None,
                        AuthenticationDetails = JObject.FromObject(new { token = "irrelevant" })
                    }
                }
            }
        };

        // Act & Assert
        var ex = await Assert.ThrowsAsync<AuthenticationException>(
            () => sut.GetAuthenticationAsync(appConfig));
        Assert.Contains("No Basic authentication step", ex.Message);
    }

    // Verifies BuildAuthUrl produces the correct URL from the GET endpoint
    [Fact]
    public async Task GetAuthenticationAsync_CallsCorrectAuthUrl()
    {
        // Arrange
        string? capturedUrl = null;

        var handler = new Mock<HttpMessageHandler>();
        handler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>(
                (req, _) => capturedUrl = req.RequestUri?.ToString())
            .ReturnsAsync(AsnbSuccessResponse());

        var httpClient = new HttpClient(handler.Object);
        var mockHttpClientFactory = new Mock<IHttpClientFactory>();
        mockHttpClientFactory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var (encryptedPassword, _) = EncryptTestPassword();
        _mockSecretManager.Setup(x => x.GetSecretAsync(TestSecretRef)).ReturnsAsync(encryptedPassword);

        var mockOptions = new Mock<IOptions<AppSettings>>();
        mockOptions.Setup(x => x.Value).Returns(new AppSettings { EncryptionKey = TestEncryptionKey });

        var sut = new ASNBKioskIntegration(
            _mockAuthContext.Object,
            mockHttpClientFactory.Object,
            _mockConfiguration.Object,
            _mockLogger.Object,
            mockOptions.Object,
            _mockSecretManager.Object);

        var appConfig = BuildValidAppConfig();

        // Act
        await sut.GetAuthenticationAsync(appConfig);

        // Assert
        Assert.NotNull(capturedUrl);
        Assert.Equal(
            "https://kiosk-dev.myasnb.com.my/ASNBAPI4/api/TokenAuth/Authenticate",
            capturedUrl);
    }

    // GET endpoint missing '/api' segment — BuildAuthUrl must throw clearly
    [Fact]
    public async Task GetAuthenticationAsync_Throws_WhenGetEndpointHasNoApiSegment()
    {
        // Arrange
        var sut = CreateSut(AsnbSuccessResponse());
        var appConfig = BuildValidAppConfig(
            getEndpoint: "https://kiosk-dev.myasnb.com.my/ASNBAPI4/services/users");

        // Act & Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.GetAuthenticationAsync(appConfig));
        Assert.Contains("'/api' segment not found", ex.Message);
    }

    // BasicAuthentication missing KeyVaultReference — must throw clear AuthenticationException
    [Fact]
    public async Task GetAuthenticationAsync_Throws_WhenKeyVaultReferenceIsMissing()
    {
        // Arrange
        var sut = CreateSut(AsnbSuccessResponse());
        var iv = Convert.ToBase64String(new byte[16]);
        var appConfig = BuildValidAppConfig() with
        {
            AuthenticationFlow = new AuthenticationFlow
            {
                AppId = TestAppId,
                Steps = new List<AuthenticationFlowStep>
                {
                    new AuthenticationFlowStep
                    {
                        StepTitle = "ASNB Basic Auth",
                        StepOrder = 1,
                        AuthenticationMethod = AuthenticationMethods.Basic,
                        IsRequired = true,
                        OnFailureAction = AuthOnFailureAction.None,
                        AuthenticationDetails = JObject.FromObject(new BasicAuthentication
                        {
                            Username = TestUsername,
                            AuthHeaderName = "Bearer",
                            KeyVaultReference = null,
                            EncryptedData = new EncryptedData { IV = iv }
                        })
                    }
                }
            }
        };

        // Act & Assert
        var ex = await Assert.ThrowsAsync<AuthenticationException>(
            () => sut.GetAuthenticationAsync(appConfig));
        Assert.Contains("KeyVaultReference is required", ex.Message);
    }

    // BasicAuthentication missing EncryptedData.IV — must throw clear AuthenticationException
    [Fact]
    public async Task GetAuthenticationAsync_Throws_WhenEncryptedDataIVIsMissing()
    {
        // Arrange
        var sut = CreateSut(AsnbSuccessResponse());
        var appConfig = BuildValidAppConfig() with
        {
            AuthenticationFlow = new AuthenticationFlow
            {
                AppId = TestAppId,
                Steps = new List<AuthenticationFlowStep>
                {
                    new AuthenticationFlowStep
                    {
                        StepTitle = "ASNB Basic Auth",
                        StepOrder = 1,
                        AuthenticationMethod = AuthenticationMethods.Basic,
                        IsRequired = true,
                        OnFailureAction = AuthOnFailureAction.None,
                        AuthenticationDetails = JObject.FromObject(new BasicAuthentication
                        {
                            Username = TestUsername,
                            AuthHeaderName = "Bearer",
                            KeyVaultReference = TestSecretRef,
                            EncryptedData = null
                        })
                    }
                }
            }
        };

        // Act & Assert
        var ex = await Assert.ThrowsAsync<AuthenticationException>(
            () => sut.GetAuthenticationAsync(appConfig));
        Assert.Contains("EncryptedData.IV is required", ex.Message);
    }

    // ---- GetAsync: GetAllUsers + pick by login ----

    private const string UsersJson = """
        {"result":{"kmsUserList":[
          {"name":"Administrator","login":"admin","staffNo":"99999"},
          {"name":"KIOSK Uat User 16","login":"asnb.kioskuatuser16","staffNo":"04785"}
        ],"responseCode":0,"msg":"SUCCESS"},"success":true,"error":null,"__abp":true}
        """;

    // The token POST gets a valid token; the GetAllUsers GET gets the supplied reply.
    private ASNBKioskIntegration CreateGetSut(HttpResponseMessage getResponse, Action<HttpRequestMessage>? captureGet = null)
    {
        var (encryptedPassword, _) = EncryptTestPassword();
        _mockSecretManager.Setup(x => x.GetSecretAsync(TestSecretRef)).ReturnsAsync(encryptedPassword);

        var handler = new Mock<HttpMessageHandler>();
        handler
            .Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) =>
            {
                if (req.Method == HttpMethod.Post) return AsnbSuccessResponse();
                captureGet?.Invoke(req);
                return getResponse;
            });

        var factory = new Mock<IHttpClientFactory>();
        // A fresh client per call, like the real factory: the auth step disposes the one it gets.
        factory.Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler.Object, disposeHandler: false));

        var options = new Mock<IOptions<AppSettings>>();
        options.Setup(x => x.Value).Returns(new AppSettings { EncryptionKey = TestEncryptionKey });

        return new ASNBKioskIntegration(
            _mockAuthContext.Object, factory.Object, _mockConfiguration.Object,
            _mockLogger.Object, options.Object, _mockSecretManager.Object);
    }

    private static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body) };

    private static ActionStep GetStep(string? endpoint = TestGetEndpoint) =>
        new() { StepOrder = 1, HttpVerb = HttpVerbs.GET, EndPoint = endpoint! };

    [Fact]
    public async Task GetAsync_ReturnsTheUserWhoseLoginMatches()
    {
        string? calledUrl = null;
        var sut = CreateGetSut(Reply(UsersJson), req => calledUrl = req.RequestUri?.ToString());

        var user = await sut.GetAsync("asnb.kioskuatuser16", BuildValidAppConfig(), GetStep(), "corr-1");

        Assert.Equal("asnb.kioskuatuser16", user.Identifier);
        Assert.Equal("asnb.kioskuatuser16", user.UserName);
        Assert.Equal(TestGetEndpoint, calledUrl);
    }

    [Theory]
    [InlineData("ASNB.KioskUatUser16")]
    [InlineData("  asnb.kioskuatuser16  ")]
    public async Task GetAsync_MatchIgnoresCaseAndSurroundingWhitespace(string identifier)
    {
        var sut = CreateGetSut(Reply(UsersJson));

        var user = await sut.GetAsync(identifier, BuildValidAppConfig(), GetStep(), "corr-1");

        // UserName comes from the Kiosk record; the Identifier is echoed back as given.
        Assert.Equal("asnb.kioskuatuser16", user.UserName);
        Assert.Equal(identifier, user.Identifier);
    }

    [Fact]
    public async Task GetAsync_Throws_NotFound_WhenNoUserHasThatLogin()
    {
        var sut = CreateGetSut(Reply(UsersJson));

        var ex = await Assert.ThrowsAsync<Mapper.Common.Exceptions.NotFoundException>(
            () => sut.GetAsync("nobody", BuildValidAppConfig(), GetStep(), "corr-1"));
        Assert.Contains("nobody", ex.Message);
    }

    [Fact]
    public async Task GetAsync_Throws_NotFound_WhenUserListIsEmpty()
    {
        var sut = CreateGetSut(Reply("""{"result":{"kmsUserList":[]},"success":true}"""));

        await Assert.ThrowsAsync<Mapper.Common.Exceptions.NotFoundException>(
            () => sut.GetAsync("admin", BuildValidAppConfig(), GetStep(), "corr-1"));
    }

    [Fact]
    public async Task GetAsync_Throws_WhenResponseIsNotJson()
    {
        var sut = CreateGetSut(Reply("<html>gateway error</html>"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.GetAsync("admin", BuildValidAppConfig(), GetStep(), "corr-1"));
        Assert.Contains("not valid JSON", ex.Message);
    }

    [Theory]
    [InlineData("""{"result":null,"success":false}""")]
    [InlineData("""{"result":{"responseCode":0},"success":true}""")]
    [InlineData("""{"result":{"kmsUserList":{"login":"admin"}},"success":true}""")]
    public async Task GetAsync_Throws_WhenKmsUserListIsMissingOrNotAnArray(string body)
    {
        var sut = CreateGetSut(Reply(body));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.GetAsync("admin", BuildValidAppConfig(), GetStep(), "corr-1"));
        Assert.Contains("kmsUserList", ex.Message);
    }

    [Fact]
    public async Task GetAsync_Throws_HttpRequestException_WithoutBody_WhenStatusIsNotSuccess()
    {
        var sut = CreateGetSut(Reply("""{"secret":"do-not-leak"}""", HttpStatusCode.InternalServerError));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => sut.GetAsync("admin", BuildValidAppConfig(), GetStep(), "corr-1"));
        Assert.Contains("InternalServerError", ex.Message);
        Assert.DoesNotContain("do-not-leak", ex.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetAsync_Throws_WhenIdentifierIsBlank(string? identifier)
    {
        var sut = CreateGetSut(Reply(UsersJson));

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => sut.GetAsync(identifier!, BuildValidAppConfig(), GetStep(), "corr-1"));
        Assert.Equal("identifier", ex.ParamName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task GetAsync_Throws_WhenEndpointIsMissing(string? endpoint)
    {
        var sut = CreateGetSut(Reply(UsersJson));

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => sut.GetAsync("admin", BuildValidAppConfig(), GetStep(endpoint), "corr-1"));
        Assert.Equal("actionStep", ex.ParamName);
    }

    [Fact]
    public async Task GetAsync_Throws_WhenActionStepIsNull()
    {
        var sut = CreateGetSut(Reply(UsersJson));

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => sut.GetAsync("admin", BuildValidAppConfig(), null!, "corr-1"));
    }

    // ---- UpdateAsync: groupID 0 -> null for a suspended user ----

    private const string TestUpdateEndpoint = "https://kiosk-dev.myasnb.com.my/ASNBAPI4/api/services/app/KMSUser/UpdateKMSUser";

    // The token POST gets a valid token; the update request's body and verb are captured.
    private ASNBKioskIntegration CreateUpdateSut(Action<HttpMethod, string> captureUpdate, HttpResponseMessage? updateResponse = null)
    {
        var (encryptedPassword, _) = EncryptTestPassword();
        _mockSecretManager.Setup(x => x.GetSecretAsync(TestSecretRef)).ReturnsAsync(encryptedPassword);

        var handler = new Mock<HttpMessageHandler>();
        handler
            .Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken _) =>
            {
                if (req.Method == HttpMethod.Post) return AsnbSuccessResponse();
                captureUpdate(req.Method, req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                return updateResponse ?? Reply("""{"result":{},"success":true,"error":null,"__abp":true}""");
            });

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler.Object, disposeHandler: false));

        var options = new Mock<IOptions<AppSettings>>();
        options.Setup(x => x.Value).Returns(new AppSettings { EncryptionKey = TestEncryptionKey });

        return new ASNBKioskIntegration(
            _mockAuthContext.Object, factory.Object, _mockConfiguration.Object,
            _mockLogger.Object, options.Object, _mockSecretManager.Object);
    }

    private static ActionStep UpdateStep() =>
        new() { StepOrder = 1, HttpVerb = HttpVerbs.PUT, EndPoint = TestUpdateEndpoint };

    private static JObject UserPayload(int status, int groupId) => new()
    {
        ["login"] = "uat.kioskuser5",
        ["email"] = "uat.kioskuser5@kloudynet.com",
        ["name"] = "UAT Kiosk User 5",
        ["tel"] = "114579013",
        ["groupID"] = groupId,
        ["status"] = status
    };

    private async Task<JObject> SendUpdateAsync(JObject payload)
    {
        string? body = null;
        var sut = CreateUpdateSut((_, b) => body = b);

        await sut.UpdateAsync(payload, new Core2EnterpriseUser { Identifier = "uat.kioskuser5" },
            TestAppId, BuildValidAppConfig(), UpdateStep(), "corr-1");

        Assert.NotNull(body);
        return JObject.Parse(body!);
    }

    [Fact]
    public async Task UpdateAsync_SendsGroupIdAsNull_WhenStatusIs1AndGroupIdIs0()
    {
        var sent = await SendUpdateAsync(UserPayload(status: 1, groupId: 0));

        Assert.Equal(JTokenType.Null, sent["groupID"]!.Type);
        // The rest of the payload is unchanged.
        Assert.Equal(1, sent["status"]!.Value<int>());
        Assert.Equal("uat.kioskuser5", sent["login"]!.Value<string>());
        Assert.Equal("uat.kioskuser5@kloudynet.com", sent["email"]!.Value<string>());
        Assert.Equal("UAT Kiosk User 5", sent["name"]!.Value<string>());
        Assert.Equal("114579013", sent["tel"]!.Value<string>());
    }

    [Fact]
    public async Task UpdateAsync_KeepsGroupId0_WhenStatusIsActive()
    {
        var sent = await SendUpdateAsync(UserPayload(status: 0, groupId: 0));

        Assert.Equal(JTokenType.Integer, sent["groupID"]!.Type);
        Assert.Equal(0, sent["groupID"]!.Value<int>());
    }

    [Fact]
    public async Task UpdateAsync_KeepsGroupId_WhenStatusIs1AndGroupIdIsNotZero()
    {
        var sent = await SendUpdateAsync(UserPayload(status: 1, groupId: 34));

        Assert.Equal(34, sent["groupID"]!.Value<int>());
    }

    [Fact]
    public async Task UpdateAsync_DoesNotAddGroupId_WhenPayloadHasNone()
    {
        var payload = UserPayload(status: 1, groupId: 0);
        payload.Remove("groupID");

        var sent = await SendUpdateAsync(payload);

        Assert.Null(sent.Property("groupID"));
    }

    [Fact]
    public async Task UpdateAsync_DoesNotChangeThePayloadObjectItWasGiven()
    {
        var payload = UserPayload(status: 1, groupId: 0);

        await SendUpdateAsync(payload);

        Assert.Equal(JTokenType.Integer, payload["groupID"]!.Type);
        Assert.Equal(0, payload["groupID"]!.Value<int>());
    }

    [Fact]
    public async Task UpdateAsync_Throws_WhenKioskRejectsTheUpdate()
    {
        var sut = CreateUpdateSut((_, _) => { },
            Reply("""{"result":null,"success":false,"error":{"message":"Invalid GroupID!"}}""", HttpStatusCode.InternalServerError));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => sut.UpdateAsync(
            UserPayload(status: 1, groupId: 0), new Core2EnterpriseUser { Identifier = "uat.kioskuser5" },
            TestAppId, BuildValidAppConfig(), UpdateStep(), "corr-1"));
        Assert.Contains("Invalid GroupID!", ex.Message);
    }

    // Auth endpoint returns non-2xx — must throw AuthenticationException with status code and body
    [Fact]
    public async Task GetAuthenticationAsync_Throws_WhenAuthEndpointReturnsNonSuccess()
    {
        // Arrange
        var unauthorizedResponse = new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("{\"message\":\"Invalid credentials\"}")
        };
        var sut = CreateSut(unauthorizedResponse);
        var appConfig = BuildValidAppConfig();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<AuthenticationException>(
            () => sut.GetAuthenticationAsync(appConfig));
        Assert.Contains("ASNB Kiosk auth HTTP call failed", ex.Message);
        Assert.Contains("Unauthorized", ex.Message);
    }
}
