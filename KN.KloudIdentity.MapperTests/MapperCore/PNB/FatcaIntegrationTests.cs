using System.Net;
using System.Text;
using KN.KI.LogAggregator.Library.Abstractions;
using KN.KloudIdentity.Mapper;
using KN.KloudIdentity.Mapper.Common.Exceptions;
using KN.KloudIdentity.Mapper.Domain;
using KN.KloudIdentity.Mapper.Domain.Application;
using KN.KloudIdentity.Mapper.Domain.Mapping;
using KN.KloudIdentity.Mapper.MapperCore;
using KN.KloudIdentity.Mapper.MapperCore.User;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.SCIM;
using Moq;
using Moq.Protected;
using Newtonsoft.Json.Linq;

namespace KN.KloudIdentity.MapperTests.MapperCore.PNB;

/// <summary>
/// Tests for <see cref="FatcaIntegration"/> (issue #190, plan-190-fatca-integration.md).
/// </summary>
public class FatcaIntegrationTests
{
    private const string FatcaAppId = "fatca";
    private const string Prefix = "urn:kn:ki:schema:";
    private const string BaseUrl = "https://fatca.test";
    private const string GetUsersEndpoint = BaseUrl + "/api/users/getUsers";
    private const string AccessBase = BaseUrl + "/api/users/maker/initiateUserAccessRequest/";
    private const string DeleteEndpoint = AccessBase + "{0}/DELETE_USER";
    private const string UpdateEndpoint = BaseUrl + "/api/users/maker/initiateUserUpdateRequest";

    private sealed record SentRequest(HttpMethod Method, string Url, string? Body);

    #region Helpers

    private static IOptions<AppSettings> Options(AppSettings settings)
    {
        var options = new Mock<IOptions<AppSettings>>();
        options.Setup(x => x.Value).Returns(settings);
        return options.Object;
    }

    private static AppSettings RoutingSettings() => new()
    {
        IntegrationMappings = new IntegrationMappings
        {
            AppIdToIntegration = new Dictionary<string, string> { [FatcaAppId] = nameof(FatcaIntegration) },
            DefaultIntegration = new Dictionary<string, string> { ["REST"] = nameof(RESTIntegrationV4) }
        }
    };

    /// <summary>
    /// Creates the integration with a mocked HTTP handler. Every request is recorded in <paramref name="sent"/>.
    /// Without <paramref name="reply"/> every call gets HTTP 200 with an empty successful reply.
    /// </summary>
    private static TestFatcaIntegration CreateSut(
        out List<SentRequest> sent,
        Func<SentRequest, HttpResponseMessage>? reply = null,
        AppSettings? settings = null,
        PatchOperationContext? patchContext = null)
    {
        var requests = new List<SentRequest>();
        sent = requests;

        var authContext = new Mock<IAuthContext>();
        authContext
            .Setup(x => x.GetTokenListAsync(It.IsAny<object>(), It.IsAny<SCIMDirections>()))
            .ReturnsAsync(new Dictionary<int, string>()); // no auth steps: no headers added

        var handler = new Mock<HttpMessageHandler>();
        handler
            .Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage request, CancellationToken _) =>
            {
                var recorded = new SentRequest(request.Method, request.RequestUri!.ToString(),
                    request.Content?.ReadAsStringAsync().GetAwaiter().GetResult());
                requests.Add(recorded);
                return reply?.Invoke(recorded) ?? Json(HttpStatusCode.OK, """{"status":true,"data":[]}""");
            });

        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler.Object));

        // GetIDValue strips this prefix from the Identifier row's destination.
        var configuration = new Mock<IConfiguration>();
        configuration.Setup(c => c["urnPrefix"]).Returns(Prefix);

        return new TestFatcaIntegration(
            authContext.Object,
            httpClientFactory.Object,
            configuration.Object,
            new Mock<IKloudIdentityLogger>().Object,
            Options(settings ?? new AppSettings()),
            patchContext ?? new PatchOperationContext());
    }

    private static TestFatcaIntegration CreateSut(AppSettings? settings = null) => CreateSut(out _, null, settings);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string GetUsersReply(params string[] usernames) =>
        new JObject
        {
            ["status"] = true,
            ["data"] = new JArray(usernames.Select(u => new JObject
            {
                ["username"] = u,
                ["branchId"] = "ASNBHQ002",
                ["agentCode"] = "ASNB",
                ["isActive"] = true
            })),
            ["message"] = "Successful"
        }.ToString();

    private static AttributeSchema Row(string destination, string source,
        MappingTypes mappingType = MappingTypes.Direct) => new()
    {
        AppId = FatcaAppId,
        DestinationField = Prefix + destination,
        DestinationType = AttributeDataTypes.String,
        MappingType = mappingType,
        SourceValue = source
    };

    /// <summary>
    /// FATCA app with CREATE (<paramref name="createStep"/>, default <see cref="CreateUserStep"/>), GET (getUsers),
    /// EDIT (UPDATE_USER, UPDATE_USER_ROLE) and DELETE (<paramref name="deleteEndpoint"/>) steps.
    /// </summary>
    private static AppConfig AppConfig(string? deleteEndpoint = DeleteEndpoint, ActionStep? createStep = null) => new()
    {
        AppId = FatcaAppId,
        AuthenticationDetails = default!,
        IntegrationMethodOutbound = IntegrationMethods.REST,
        Actions = new List<Mapper.Domain.Application.Action>
        {
            new()
            {
                AppId = FatcaAppId,
                ActionName = ActionNames.CREATE,
                ActionTarget = ActionTargets.USER,
                ActionSteps = new List<ActionStep> { createStep ?? CreateUserStep }
            },
            new()
            {
                AppId = FatcaAppId,
                ActionName = ActionNames.EDIT,
                ActionTarget = ActionTargets.USER,
                ActionSteps = new List<ActionStep> { UpdateUserStep, UpdateRoleStep }
            },
            new()
            {
                AppId = FatcaAppId,
                ActionName = ActionNames.GET,
                ActionTarget = ActionTargets.USER,
                ActionSteps = new List<ActionStep> { GetStep() }
            },
            new()
            {
                AppId = FatcaAppId,
                ActionName = ActionNames.DELETE,
                ActionTarget = ActionTargets.USER,
                ActionSteps = deleteEndpoint == null
                    ? new List<ActionStep>()
                    : new List<ActionStep> { DeleteStep(deleteEndpoint) }
            }
        }
    };

    private static ActionStep DeleteStep(string endpoint = DeleteEndpoint, HttpVerbs verb = HttpVerbs.POST) => new()
    {
        StepOrder = 1,
        HttpVerb = verb,
        EndPoint = endpoint
    };

    /// <summary>getUsers returns <paramref name="usernames"/>; every other call succeeds.</summary>
    private static Func<SentRequest, HttpResponseMessage> FatcaReplies(params string[] usernames) => request =>
        request.Url == GetUsersEndpoint
            ? Json(HttpStatusCode.OK, GetUsersReply(usernames))
            : Json(HttpStatusCode.OK, """{"status":true,"data":{"keycloakStatus":true},"message":"Successful"}""");

    private static ActionStep GetStep() => new()
    {
        StepOrder = 1,
        HttpVerb = HttpVerbs.POST,
        EndPoint = GetUsersEndpoint
    };

    private static Core2EnterpriseUser User(string? userName = "testuser6", params string[] roles)
    {
        var user = new Core2EnterpriseUser { UserName = userName };
        user.Name = new Name { GivenName = "Test", FamilyName = "User6" };
        user.Roles = roles.Select(v => new Role { Value = v }).ToList();
        return user;
    }

    /// <summary>Exposes the protected members under test.</summary>
    private sealed class TestFatcaIntegration(
        IAuthContext authContext,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        IKloudIdentityLogger logger,
        IOptions<AppSettings> appSettings,
        IPatchOperationContext patchOperationContext)
        : FatcaIntegration(authContext, httpClientFactory, configuration, logger, appSettings, patchOperationContext)
    {
        public Task ChangeAccessPublicAsync(string username, string action, AppConfig appConfig) =>
            ChangeAccessAsync(username, action, appConfig, "corr-1");

        public static string Url(string template, string username, string action) =>
            BuildAccessUrl(template, username, action);
    }

    /// <summary>Exposes the protected reply check.</summary>
    private sealed class ReplyProbe : FatcaIntegration
    {
        private ReplyProbe() : base(null!, null!, null!, null!, null!, null!) { }

        public static JObject Check(string body) =>
            EnsureFatcaSuccess(body, "test", new AppConfig { AppId = FatcaAppId, AuthenticationDetails = default! },
                "corr-1");
    }

    #endregion

    #region Phase 1: skeleton and routing

    private static IntegrationBaseFactory CreateFactory()
    {
        var settings = RoutingSettings();
        var rest = new RESTIntegrationV4(
            new Mock<IAuthContext>().Object,
            new Mock<IHttpClientFactory>().Object,
            new Mock<IConfiguration>().Object,
            new Mock<IKloudIdentityLogger>().Object,
            Options(settings));

        var fatca = new FatcaIntegration(
            new Mock<IAuthContext>().Object,
            new Mock<IHttpClientFactory>().Object,
            new Mock<IConfiguration>().Object,
            new Mock<IKloudIdentityLogger>().Object,
            Options(settings),
            new PatchOperationContext());

        return new IntegrationBaseFactory(new List<IIntegrationBaseV2> { rest, fatca }, Options(settings));
    }

    [Fact]
    public void Constructor_SetsIntegrationMethodToRest()
    {
        var sut = CreateSut();

        Assert.Equal(IntegrationMethods.REST, sut.IntegrationMethod);
        Assert.IsAssignableFrom<RESTIntegrationV4>(sut);
    }

    [Fact]
    public void Factory_ResolvesFatcaIntegration_ForFatcaAppId()
    {
        var integration = CreateFactory().GetIntegration(IntegrationMethods.REST, FatcaAppId);

        Assert.IsType<FatcaIntegration>(integration);
    }

    [Fact]
    public void Factory_ResolvesDefaultRestIntegration_ForOtherAppIds()
    {
        var integration = CreateFactory().GetIntegration(IntegrationMethods.REST, "some-other-app");

        Assert.IsType<RESTIntegrationV4>(integration);
    }

    #endregion

    #region Phase 2: payload mapping

    [Fact]
    public async Task MapAndPreparePayload_MapsRolesToDistinctStringArray()
    {
        var sut = CreateSut();
        var schema = new List<AttributeSchema>
        {
            Row("username", "UserName"),
            Row("roles", "Roles"),
            Row("action", "CREATE_USER", MappingTypes.Constant)
        };

        var payload = (JObject)await sut.MapAndPreparePayloadAsync(schema,
            User("testuser6", "FATCA_ROLE_TELLER", "FATCA_ROLE_SMS_MAKER", "fatca_role_teller", " "));

        Assert.Equal(new[] { "FATCA_ROLE_TELLER", "FATCA_ROLE_SMS_MAKER" },
            payload["roles"]!.Select(t => t.Value<string>()).ToArray());
        Assert.Equal("testuser6", payload.Value<string>("username"));
        Assert.Equal("CREATE_USER", payload.Value<string>("action"));
    }

    [Fact]
    public async Task MapAndPreparePayload_NoRoleValues_LeavesRolesOut()
    {
        var sut = CreateSut();
        var schema = new List<AttributeSchema> { Row("username", "UserName"), Row("roles", "Roles") };

        var payload = (JObject)await sut.MapAndPreparePayloadAsync(schema, User("testuser6"));

        Assert.False(payload.ContainsKey("roles"));
        Assert.Equal("testuser6", payload.Value<string>("username"));
    }

    [Fact]
    public async Task MapAndPreparePayload_RolesNotMapped_AddsNoRoles()
    {
        var sut = CreateSut();
        var schema = new List<AttributeSchema> { Row("username", "UserName") };

        var payload = (JObject)await sut.MapAndPreparePayloadAsync(schema, User("testuser6", "FATCA_ROLE_TELLER"));

        Assert.False(payload.ContainsKey("roles"));
    }

    [Fact]
    public async Task MapAndPreparePayload_LeavesIdentifierRowOutOfTheBody()
    {
        var sut = CreateSut();
        var schema = new List<AttributeSchema>
        {
            Row("username", "UserName"),
            Row("data.username", "Identifier")
        };

        var payload = (JObject)await sut.MapAndPreparePayloadAsync(schema, User("testuser6"));

        Assert.False(payload.ContainsKey("data.username"));
        Assert.False(payload.ContainsKey("data"));
        Assert.Single(payload.Properties());
    }

    #endregion

    #region Phase 2: GetAsync / user lookup

    [Fact]
    public async Task GetAsync_PostsUsernameToGetStep_AndReturnsExactMatchIgnoringCase()
    {
        var sut = CreateSut(out var sent, _ => Json(HttpStatusCode.OK, GetUsersReply("testuser60", "testuser6")));

        var user = await sut.GetAsync("TestUser6", AppConfig(), GetStep(), "corr-1");

        Assert.Equal("TestUser6", user.Identifier);
        Assert.Equal("testuser6", user.UserName);

        var request = Assert.Single(sent);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(GetUsersEndpoint, request.Url);
        Assert.Equal("TestUser6", JObject.Parse(request.Body!).Value<string>("username"));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("null", true)]
    public async Task GetAsync_ReportsActiveFromFatcaIsActive(string isActive, bool expected)
    {
        // Entra sends active in the PATCH only when it differs from what GET reported; a disabled user
        // reported as inactive by default never received active=false.
        var reply = $$"""{"status":true,"data":[{"username":"testuser6","isActive":{{isActive}}}],"message":"Successful"}""";
        var sut = CreateSut(out _, _ => Json(HttpStatusCode.OK, reply));

        var user = await sut.GetAsync("testuser6", AppConfig(), GetStep(), "corr-1");

        Assert.Equal(expected, user.Active);
    }

    [Fact]
    public async Task GetAsync_OnlyPartialMatch_ThrowsNotFound()
    {
        var sut = CreateSut(out _, _ => Json(HttpStatusCode.OK, GetUsersReply("testuser60", "testuser61")));

        await Assert.ThrowsAsync<NotFoundException>(() => sut.GetAsync("testuser6", AppConfig(), GetStep(), "corr-1"));
    }

    [Fact]
    public async Task GetAsync_EmptyData_ThrowsNotFound()
    {
        var sut = CreateSut(out _, _ => Json(HttpStatusCode.OK, GetUsersReply()));

        await Assert.ThrowsAsync<NotFoundException>(() => sut.GetAsync("testuser6", AppConfig(), GetStep(), "corr-1"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetAsync_EmptyIdentifier_ThrowsWithoutCallingFatca(string identifier)
    {
        var sut = CreateSut(out var sent);

        await Assert.ThrowsAsync<ArgumentException>(() => sut.GetAsync(identifier, AppConfig(), GetStep(), "corr-1"));
        Assert.Empty(sent);
    }

    [Fact]
    public async Task GetAsync_Http200WithStatusFalse_Throws()
    {
        var sut = CreateSut(out _, _ => Json(HttpStatusCode.OK,
            """{"status":false,"data":null,"message":"Access denied"}"""));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => sut.GetAsync("testuser6", AppConfig(), GetStep(), "corr-1"));
        Assert.Contains("Access denied", ex.Message);
    }

    [Fact]
    public async Task GetAsync_HttpError_Throws()
    {
        var sut = CreateSut(out _, _ => Json(HttpStatusCode.InternalServerError, "oops"));

        await Assert.ThrowsAsync<HttpRequestException>(() => sut.GetAsync("testuser6", AppConfig(), GetStep(), "corr-1"));
    }

    [Fact]
    public async Task GetAsync_SameUserTwiceInOneRequest_CallsFatcaOnce()
    {
        var sut = CreateSut(out var sent, _ => Json(HttpStatusCode.OK, GetUsersReply("testuser6")));

        await sut.GetAsync("testuser6", AppConfig(), GetStep(), "corr-1");
        await sut.GetAsync("TESTUSER6", AppConfig(), GetStep(), "corr-1");

        Assert.Single(sent);
    }

    [Fact]
    public async Task GetAsync_NullStep_Throws()
    {
        var sut = CreateSut();

        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.GetAsync("testuser6", AppConfig(), null!, "corr-1"));
    }

    #endregion

    #region Phase 2: reply check

    [Fact]
    public void EnsureFatcaSuccess_StatusTrue_ReturnsReply()
    {
        var reply = ReplyProbe.Check("""{"status":true,"data":{"keycloakStatus":true},"message":"Successful"}""");

        Assert.True(reply.Value<bool>("status"));
    }

    [Theory]
    [InlineData("""{"status":false,"message":"Failed"}""")]
    [InlineData("""{"status":"true","message":"Failed"}""")]
    [InlineData("""{"message":"Failed"}""")]
    [InlineData("""{"status":true,"data":{"keycloakStatus":false},"message":"Failed"}""")]
    public void EnsureFatcaSuccess_FailedReply_ThrowsWithFatcaMessage(string body)
    {
        var ex = Assert.Throws<HttpRequestException>(() => ReplyProbe.Check(body));

        Assert.Contains("Failed", ex.Message);
    }

    [Fact]
    public void EnsureFatcaSuccess_NotJson_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => ReplyProbe.Check("<html>error</html>"));
    }

    #endregion

    #region Phase 3: access changes and DeleteAsync

    [Fact]
    public async Task DeleteAsync_PostsAgentCodeAndBranchIdFromFatca_ToDeleteEndpoint()
    {
        var sut = CreateSut(out var sent, FatcaReplies("testuser6"));

        await sut.DeleteAsync("testuser6", FatcaAppId, AppConfig(), DeleteStep(), "corr-1");

        Assert.Equal(2, sent.Count);
        Assert.Equal(GetUsersEndpoint, sent[0].Url);

        var delete = sent[1];
        Assert.Equal(HttpMethod.Post, delete.Method);
        Assert.Equal(AccessBase + "testuser6/DELETE_USER", delete.Url);
        var body = JObject.Parse(delete.Body!);
        Assert.Equal("ASNB", body.Value<string>("agentCode"));
        Assert.Equal("ASNBHQ002", body.Value<string>("branchId"));
    }

    [Fact]
    public async Task DeleteAsync_UsesFatcaSpellingOfUsernameInPath()
    {
        var sut = CreateSut(out var sent, FatcaReplies("testuser6"));

        await sut.DeleteAsync("TestUser6", FatcaAppId, AppConfig(), DeleteStep(), "corr-1");

        Assert.Equal(AccessBase + "testuser6/DELETE_USER", sent[1].Url);
    }

    [Fact]
    public async Task DeleteAsync_UserNotInFatca_ThrowsNotFound_WithoutDeleting()
    {
        var sut = CreateSut(out var sent, FatcaReplies());

        await Assert.ThrowsAsync<NotFoundException>(
            () => sut.DeleteAsync("testuser6", FatcaAppId, AppConfig(), DeleteStep(), "corr-1"));
        Assert.Single(sent);
    }

    [Fact]
    public async Task DeleteAsync_StatusFalse_ThrowsWithFatcaMessage()
    {
        var sut = CreateSut(out _, request => request.Url == GetUsersEndpoint
            ? Json(HttpStatusCode.OK, GetUsersReply("testuser6"))
            : Json(HttpStatusCode.OK, """{"status":false,"data":null,"message":"User is still active"}"""));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => sut.DeleteAsync("testuser6", FatcaAppId, AppConfig(), DeleteStep(), "corr-1"));
        Assert.Contains("User is still active", ex.Message);
    }

    [Fact]
    public async Task DeleteAsync_HttpError_Throws()
    {
        var sut = CreateSut(out _, request => request.Url == GetUsersEndpoint
            ? Json(HttpStatusCode.OK, GetUsersReply("testuser6"))
            : Json(HttpStatusCode.BadRequest, "bad request"));

        await Assert.ThrowsAsync<HttpRequestException>(
            () => sut.DeleteAsync("testuser6", FatcaAppId, AppConfig(), DeleteStep(), "corr-1"));
    }

    [Fact]
    public async Task DeleteAsync_NonPostStep_ThrowsWithoutCallingFatca()
    {
        var sut = CreateSut(out var sent, FatcaReplies("testuser6"));

        await Assert.ThrowsAsync<NotSupportedException>(() => sut.DeleteAsync("testuser6", FatcaAppId, AppConfig(),
            DeleteStep(verb: HttpVerbs.DELETE), "corr-1"));
        Assert.Empty(sent);
    }

    [Theory]
    [InlineData("DISABLE_USER")]
    [InlineData("ENABLE_USER")]
    public async Task ChangeAccess_DerivesUrlFromDeleteStep(string action)
    {
        var sut = CreateSut(out var sent, FatcaReplies("testuser6"));

        await sut.ChangeAccessPublicAsync("testuser6", action, AppConfig());

        Assert.Equal(AccessBase + "testuser6/" + action, sent[1].Url);
        var body = JObject.Parse(sent[1].Body!);
        Assert.Equal("ASNB", body.Value<string>("agentCode"));
        Assert.Equal("ASNBHQ002", body.Value<string>("branchId"));
    }

    [Fact]
    public async Task ChangeAccess_NoDeleteStep_Throws()
    {
        var sut = CreateSut(out var sent, FatcaReplies("testuser6"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sut.ChangeAccessPublicAsync("testuser6", "DISABLE_USER", AppConfig(deleteEndpoint: null)));
        Assert.Empty(sent);
    }

    [Fact]
    public async Task ChangeAccess_UsesCachedUserFromEarlierLookup()
    {
        var sut = CreateSut(out var sent, FatcaReplies("testuser6"));

        await sut.GetAsync("testuser6", AppConfig(), GetStep(), "corr-1");
        await sut.ChangeAccessPublicAsync("testuser6", "DISABLE_USER", AppConfig());

        Assert.Equal(2, sent.Count); // one getUsers, one DISABLE_USER
        Assert.Single(sent, r => r.Url == GetUsersEndpoint);
    }

    [Fact]
    public void BuildAccessUrl_EscapesUsername_AndKeepsQuery()
    {
        var url = TestFatcaIntegration.Url(AccessBase + "{0}/DELETE_USER?tenant=pnb", "user one@pnb", "ENABLE_USER");

        Assert.Equal(AccessBase + "user%20one%40pnb/ENABLE_USER?tenant=pnb", url);
    }

    [Theory]
    [InlineData(BaseUrl + "/api/users/maker/initiateUserAccessRequest/{0}/REMOVE_USER")]  // wrong last segment
    [InlineData(BaseUrl + "/api/users/maker/initiateUserAccessRequest/DELETE_USER")]     // no {0}
    [InlineData("/api/users/maker/initiateUserAccessRequest/{0}/DELETE_USER")]           // not absolute
    public void BuildAccessUrl_InvalidDeleteEndpoint_Throws(string template)
    {
        Assert.Throws<InvalidOperationException>(() => TestFatcaIntegration.Url(template, "testuser6", "DISABLE_USER"));
    }

    #endregion

    #region Phase 4: UpdateAsync

    private static readonly ActionStep UpdateUserStep = new()
    {
        StepOrder = 1,
        HttpVerb = HttpVerbs.POST,
        EndPoint = UpdateEndpoint,
        UserAttributeSchemas = new List<AttributeSchema>
        {
            Row("username", "UserName"),
            Row("firstName", "Name:GivenName"),
            Row("lastName", "Name:FamilyName"),
            Row("action", "UPDATE_USER", MappingTypes.Constant)
        }
    };

    private static readonly ActionStep UpdateRoleStep = new()
    {
        StepOrder = 2,
        HttpVerb = HttpVerbs.POST,
        EndPoint = UpdateEndpoint,
        UserAttributeSchemas = new List<AttributeSchema>
        {
            Row("username", "UserName"),
            Row("roles", "Roles"),
            Row("action", "UPDATE_USER_ROLE", MappingTypes.Constant)
        }
    };

    private static void Patch(PatchOperationContext context, params (OperationName Name, string Path)[] operations) =>
        context.Capture(operations.Select(o => (PatchOperation2Base)new PatchOperation2Combined(o.Name, o.Path)));

    /// <summary>The user as UpdateUserV4 builds it: only what the PATCH sets, plus the stored identifier.</summary>
    private static Core2EnterpriseUser PatchedUser(bool active = false, string? givenName = null,
        params string[] roles)
    {
        var user = new Core2EnterpriseUser { Identifier = "testuser6", Active = active };
        if (givenName != null)
            user.Name = new Name { GivenName = givenName };
        user.Roles = roles.Select(v => new Role { Value = v }).ToList();
        return user;
    }

    /// <summary>getUsers returns testuser6 with the given state; every other call succeeds.</summary>
    private static Func<SentRequest, HttpResponseMessage> UpdateReplies(bool isActive = true) => request =>
        request.Url == GetUsersEndpoint
            ? Json(HttpStatusCode.OK, new JObject
            {
                ["status"] = true,
                ["data"] = new JArray(new JObject
                {
                    ["username"] = "testuser6",
                    ["firstName"] = "Test",
                    ["lastName"] = "UserUpdated6",
                    ["branchId"] = "ASNBHQ002",
                    ["agentCode"] = "ASNB",
                    ["isActive"] = isActive
                }),
                ["message"] = "Successful"
            }.ToString())
            : Json(HttpStatusCode.OK, """{"status":true,"data":{"keycloakStatus":true},"message":"Successful"}""");

    /// <summary>Runs both EDIT steps the way UpdateUserV4 does: map, then update, step by step.</summary>
    private static async Task RunUpdateAsync(FatcaIntegration sut, Core2EnterpriseUser user)
    {
        var appConfig = AppConfig();
        foreach (var step in new[] { UpdateUserStep, UpdateRoleStep })
        {
            var payload = await sut.MapAndPreparePayloadAsync(step.UserAttributeSchemas!.ToList(), user, appConfig);
            await sut.UpdateAsync(payload, user, FatcaAppId, appConfig, step, "corr-1");
        }
    }

    private static string[] Calls(IEnumerable<SentRequest> sent) =>
        sent.Select(r => r.Url == UpdateEndpoint
                ? JObject.Parse(r.Body!).Value<string>("action")!
                : r.Url == GetUsersEndpoint ? "getUsers" : r.Url[AccessBase.Length..])
            .ToArray();

    [Fact]
    public async Task Update_ActiveFalse_DisablesOnly_AndSkipsEditSteps()
    {
        var context = new PatchOperationContext();
        Patch(context, (OperationName.Replace, "active"));
        var sut = CreateSut(out var sent, UpdateReplies(isActive: true), patchContext: context);

        await RunUpdateAsync(sut, PatchedUser(active: false));

        Assert.Equal(new[] { "getUsers", "testuser6/DISABLE_USER" }, Calls(sent));
    }

    /// <summary>
    /// Runs both EDIT steps like UpdateUserV4 with step 1 optional: its exception is swallowed and step 2 runs.
    /// Returns step 2's exception, if any.
    /// </summary>
    private static async Task<Exception?> RunUpdateWithOptionalFirstStepAsync(FatcaIntegration sut,
        Core2EnterpriseUser user)
    {
        var appConfig = AppConfig();
        try
        {
            var payload1 = await sut.MapAndPreparePayloadAsync(UpdateUserStep.UserAttributeSchemas!.ToList(), user, appConfig);
            await sut.UpdateAsync(payload1, user, FatcaAppId, appConfig, UpdateUserStep, "corr-1");
        }
        catch (Exception)
        {
            // IsMandatory == false: UpdateUserV4 logs a warning and goes on.
        }

        var payload2 = await sut.MapAndPreparePayloadAsync(UpdateRoleStep.UserAttributeSchemas!.ToList(), user, appConfig);
        return await Record.ExceptionAsync(
            () => sut.UpdateAsync(payload2, user, FatcaAppId, appConfig, UpdateRoleStep, "corr-1"));
    }

    [Fact]
    public async Task Update_DisableFailsOnOptionalStep_NextStepRetriesAndPropagates()
    {
        var context = new PatchOperationContext();
        Patch(context, (OperationName.Replace, "active"));
        var sut = CreateSut(out var sent, request => request.Url.EndsWith("/DISABLE_USER")
            ? Json(HttpStatusCode.InternalServerError, "down")
            : UpdateReplies(isActive: true)(request), patchContext: context);

        var ex = await RunUpdateWithOptionalFirstStepAsync(sut, PatchedUser(active: false));

        // Not reported as done: step 2 sends DISABLE_USER again and its failure reaches UpdateUserV4.
        Assert.NotNull(ex);
        Assert.Equal(new[] { "getUsers", "testuser6/DISABLE_USER", "testuser6/DISABLE_USER" }, Calls(sent));
    }

    [Fact]
    public async Task Update_DisableFailsOnce_RetrySucceeds_RemainingStepsSkipped()
    {
        var context = new PatchOperationContext();
        Patch(context, (OperationName.Replace, "active"));
        var disableCalls = 0;
        var sut = CreateSut(out var sent, request => request.Url.EndsWith("/DISABLE_USER") && ++disableCalls == 1
            ? Json(HttpStatusCode.InternalServerError, "down")
            : UpdateReplies(isActive: true)(request), patchContext: context);

        var ex = await RunUpdateWithOptionalFirstStepAsync(sut, PatchedUser(active: false));

        Assert.Null(ex);
        Assert.Equal(new[] { "getUsers", "testuser6/DISABLE_USER", "testuser6/DISABLE_USER" }, Calls(sent));
    }

    [Theory]
    [InlineData("""{"status":false,"data":null,"message":"Invalid branch"}""")]
    [InlineData("""{"status":true,"data":{"keycloakStatus":false},"message":"Successful"}""")]
    public async Task Replace_Http200WithFatcaFailure_Throws(string reply)
    {
        // The inherited ReplaceAsync checked only the HTTP status and reported this as success.
        var sut = CreateSut(out var sent, _ => Json(HttpStatusCode.OK, reply));
        var user = PatchedUser(givenName: "Changed");
        var payload = await sut.MapAndPreparePayloadAsync(UpdateUserStep.UserAttributeSchemas!.ToList(), user, AppConfig());

        await Assert.ThrowsAsync<HttpRequestException>(
            () => sut.ReplaceAsync(payload, user, FatcaAppId, AppConfig(), UpdateUserStep, "corr-1"));
        Assert.Single(sent);
    }

    [Fact]
    public async Task Replace_Success_SendsStepBodyWithStoredUsername()
    {
        var sut = CreateSut(out var sent, UpdateReplies());
        var user = PatchedUser(givenName: "Changed");
        var payload = (JObject)await sut.MapAndPreparePayloadAsync(UpdateUserStep.UserAttributeSchemas!.ToList(), user, AppConfig());
        payload["username"] = "fatcauat.user6@kloudynet.com";

        var result = await sut.ReplaceAsync(payload, user, FatcaAppId, AppConfig(), UpdateUserStep, "corr-1");

        Assert.Same(user, result);
        var request = Assert.Single(sent);
        Assert.Equal(HttpMethod.Post, request.Method);
        var body = JObject.Parse(request.Body!);
        Assert.Equal("UPDATE_USER", body.Value<string>("action"));
        Assert.Equal("testuser6", body.Value<string>("username"));
        Assert.Equal("Changed", body.Value<string>("firstName"));
        Assert.Equal("fatcauat.user6@kloudynet.com", payload.Value<string>("username")); // caller's payload unchanged
    }

    [Fact]
    public async Task Update_ActiveFalse_UserAlreadyInactive_SendsNoDisable()
    {
        var context = new PatchOperationContext();
        Patch(context, (OperationName.Replace, "active"), (OperationName.Replace, "name.givenName"));
        var sut = CreateSut(out var sent, UpdateReplies(isActive: false), patchContext: context);

        await RunUpdateAsync(sut, PatchedUser(active: false, givenName: "Changed"));

        Assert.Equal(new[] { "getUsers" }, Calls(sent));
    }

    [Fact]
    public async Task Update_ActiveTrue_OnInactiveUser_EnablesThenUpdatesWhatChanged()
    {
        var context = new PatchOperationContext();
        Patch(context, (OperationName.Replace, "active"), (OperationName.Replace, "name.givenName"));
        var sut = CreateSut(out var sent, UpdateReplies(isActive: false), patchContext: context);

        await RunUpdateAsync(sut, PatchedUser(active: true, givenName: "Changed"));

        Assert.Equal(new[] { "getUsers", "testuser6/ENABLE_USER", "UPDATE_USER" }, Calls(sent));
    }

    [Fact]
    public async Task Update_ActiveTrue_OnActiveUser_SendsNoEnable()
    {
        var context = new PatchOperationContext();
        Patch(context, (OperationName.Replace, "active"));
        var sut = CreateSut(out var sent, UpdateReplies(isActive: true), patchContext: context);

        await RunUpdateAsync(sut, PatchedUser(active: true));

        Assert.Equal(new[] { "getUsers" }, Calls(sent));
    }

    [Fact]
    public async Task Update_WithoutActiveInPatch_MakesNoAccessCall_AndFillsUnchangedFieldsFromFatca()
    {
        var context = new PatchOperationContext();
        Patch(context, (OperationName.Replace, "name.givenName"));
        var sut = CreateSut(out var sent, UpdateReplies(isActive: true), patchContext: context);

        // Active is false here only because the PATCH leaves it out.
        await RunUpdateAsync(sut, PatchedUser(active: false, givenName: "Changed"));

        Assert.Equal(new[] { "getUsers", "UPDATE_USER" }, Calls(sent));
        var body = JObject.Parse(sent[1].Body!);
        Assert.Equal("testuser6", body.Value<string>("username"));
        Assert.Equal("Changed", body.Value<string>("firstName"));
        Assert.Equal("UserUpdated6", body.Value<string>("lastName"));
        Assert.Equal("UPDATE_USER", body.Value<string>("action"));
    }

    [Fact]
    public async Task Update_OnlyRolesChanged_SendsRoleUpdateOnly_WithoutLookup()
    {
        var context = new PatchOperationContext();
        Patch(context, (OperationName.Add, "roles"));
        var sut = CreateSut(out var sent, UpdateReplies(), patchContext: context);

        await RunUpdateAsync(sut, PatchedUser(roles: ["FATCA_ROLE_TELLER", "FATCA_ROLE_SMS_MAKER"]));

        Assert.Equal(new[] { "UPDATE_USER_ROLE" }, Calls(sent));
        var body = JObject.Parse(sent[0].Body!);
        Assert.Equal("testuser6", body.Value<string>("username"));
        Assert.Equal(new[] { "FATCA_ROLE_TELLER", "FATCA_ROLE_SMS_MAKER" },
            body["roles"]!.Select(t => t.Value<string>()).ToArray());
    }

    [Fact]
    public async Task Update_AllRolesRemoved_SendsNoEmptyRoles()
    {
        var context = new PatchOperationContext();
        Patch(context, (OperationName.Remove, "roles"));
        var sut = CreateSut(out var sent, UpdateReplies(), patchContext: context);

        await RunUpdateAsync(sut, PatchedUser());

        Assert.Empty(sent);
    }

    [Fact]
    public async Task Update_DetailsAndRolesChanged_OnReassign_LooksUserUpOnce()
    {
        var context = new PatchOperationContext();
        Patch(context, (OperationName.Replace, "active"), (OperationName.Replace, "name.givenName"),
            (OperationName.Add, "roles"));
        var sut = CreateSut(out var sent, UpdateReplies(isActive: false), patchContext: context);

        await RunUpdateAsync(sut, PatchedUser(true, "Changed", "FATCA_ROLE_TELLER"));

        Assert.Equal(new[] { "getUsers", "testuser6/ENABLE_USER", "UPDATE_USER", "UPDATE_USER_ROLE" }, Calls(sent));
    }

    [Fact]
    public async Task Update_PatchNotCaptured_SendsBothStepsAsMapped()
    {
        var sut = CreateSut(out var sent, UpdateReplies());

        await RunUpdateAsync(sut, PatchedUser(false, "Changed", "FATCA_ROLE_TELLER"));

        Assert.Equal(new[] { "UPDATE_USER", "UPDATE_USER_ROLE" }, Calls(sent));
        Assert.All(sent, r => Assert.Equal("testuser6", JObject.Parse(r.Body!).Value<string>("username")));
    }

    [Fact]
    public async Task Update_StatusFalse_ThrowsWithFatcaMessage()
    {
        var context = new PatchOperationContext();
        Patch(context, (OperationName.Add, "roles"));
        var sut = CreateSut(out _, _ => Json(HttpStatusCode.OK,
            """{"status":false,"data":null,"message":"Invalid role"}"""), patchContext: context);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => RunUpdateAsync(sut, PatchedUser(roles: "FATCA_ROLE_UNKNOWN")));
        Assert.Contains("Invalid role", ex.Message);
    }

    #endregion

    #region Phase 5: ProvisionAsync (look up before create)

    private static readonly ActionStep CreateUserStep = new()
    {
        StepOrder = 1,
        HttpVerb = HttpVerbs.POST,
        EndPoint = UpdateEndpoint,
        UserAttributeSchemas = new List<AttributeSchema>
        {
            Row("username", "UserName"),
            Row("firstName", "Name:GivenName"),
            Row("lastName", "Name:FamilyName"),
            Row("roles", "Roles"),
            Row("action", "CREATE_USER", MappingTypes.Constant),
            Row("data.username", "Identifier")
        }
    };

    private static readonly ActionStep CreateStepWithoutIdentifierRow = new()
    {
        StepOrder = 1,
        HttpVerb = HttpVerbs.POST,
        EndPoint = UpdateEndpoint,
        UserAttributeSchemas = CreateUserStep.UserAttributeSchemas!
            .Where(r => r.SourceValue != "Identifier")
            .ToList()
    };

    /// <summary>
    /// getUsers returns <paramref name="existing"/> (with <paramref name="isActive"/>); CREATE_USER replies like
    /// FATCA (request record id 2389, stored username without the domain); every other call succeeds.
    /// </summary>
    private static Func<SentRequest, HttpResponseMessage> CreateReplies(bool isActive = true,
        params string[] existing) => request =>
    {
        if (request.Url == GetUsersEndpoint)
            return Json(HttpStatusCode.OK, new JObject
            {
                ["status"] = true,
                ["data"] = new JArray(existing.Select(u => new JObject
                {
                    ["username"] = u,
                    ["branchId"] = "ASNBHQ002",
                    ["agentCode"] = "ASNB",
                    ["isActive"] = isActive
                })),
                ["message"] = "Successful"
            }.ToString());

        if (request.Url == UpdateEndpoint && JObject.Parse(request.Body!).Value<string>("action") == "CREATE_USER")
            return Json(HttpStatusCode.OK,
                """{"status":true,"data":{"id":2389,"username":"testuser6","keycloakStatus":true},"message":"Successful"}""");

        return Json(HttpStatusCode.OK, """{"status":true,"data":{"keycloakStatus":true},"message":"Successful"}""");
    };

    /// <summary>Maps and provisions with the CREATE step, the way CreateUserV4 does.</summary>
    private static async Task<Core2EnterpriseUser?> RunCreateAsync(FatcaIntegration sut, Core2EnterpriseUser user,
        AppConfig? appConfig = null)
    {
        appConfig ??= AppConfig();
        var step = appConfig.Actions!.Single(a => a.ActionName == ActionNames.CREATE).ActionSteps!.First();
        var payload = await sut.MapAndPreparePayloadAsync(step.UserAttributeSchemas!.ToList(), user, appConfig);
        return await sut.ProvisionAsync(payload, FatcaAppId, appConfig, step, "corr-1");
    }

    [Fact]
    public async Task Create_NewUser_CreatesAndReadsIdentifierFromDataUsername()
    {
        var sut = CreateSut(out var sent, CreateReplies());

        var result = await RunCreateAsync(sut, User("testuser6", "FATCA_ROLE_TELLER"));

        Assert.Equal("testuser6", result!.Identifier); // data.username, not data.id (2389)
        Assert.Equal(new[] { "getUsers", "CREATE_USER" }, Calls(sent));

        var body = JObject.Parse(sent[1].Body!);
        Assert.False(body.ContainsKey("data.username"));
        Assert.Equal(new[] { "FATCA_ROLE_TELLER" }, body["roles"]!.Select(t => t.Value<string>()).ToArray());
    }

    [Fact]
    public async Task Create_NoIdentifierRow_StillReadsDataUsername_NotRequestId()
    {
        var sut = CreateSut(out _, CreateReplies());

        var result = await RunCreateAsync(sut, User("testuser6", "FATCA_ROLE_TELLER"),
            AppConfig(createStep: CreateStepWithoutIdentifierRow));

        Assert.Equal("testuser6", result!.Identifier);
    }

    [Theory]
    [InlineData("identifier")]
    [InlineData("IDENTIFIER")]
    [InlineData(" Identifier ")]
    public async Task Create_IdentifierRowSourceInAnyCase_ReadsMappedPath_NotRequestId(string source)
    {
        // GetIDValue matches the source "Identifier" exactly; a row it misses would fall back to data.id (2389).
        var sut = CreateSut(out var sent, CreateReplies());

        var result = await RunCreateAsync(sut, User("testuser6", "FATCA_ROLE_TELLER"),
            AppConfig(createStep: CreateStepWithIdentifierRow(Row("data.username", source))));

        Assert.Equal("testuser6", result!.Identifier);
        Assert.False(JObject.Parse(sent[1].Body!).ContainsKey("data.username"));
    }

    [Fact]
    public async Task Create_MappedIdentifierPathMissingInReply_Throws_WithoutFallingBackToRequestId()
    {
        var sut = CreateSut(out _, CreateReplies());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunCreateAsync(sut,
            User("testuser6", "FATCA_ROLE_TELLER"),
            AppConfig(createStep: CreateStepWithIdentifierRow(Row("data.login", "identifier")))));

        Assert.Contains("no username", ex.Message);
        Assert.DoesNotContain("2389", ex.Message);
    }

    private static ActionStep CreateStepWithIdentifierRow(AttributeSchema identifierRow) => new()
    {
        StepOrder = 1,
        HttpVerb = HttpVerbs.POST,
        EndPoint = UpdateEndpoint,
        UserAttributeSchemas = CreateStepWithoutIdentifierRow.UserAttributeSchemas!.Append(identifierRow).ToList()
    };

    /// <summary>AppConfig whose first EDIT step (UPDATE_USER) has the given IsMandatory.</summary>
    private static AppConfig AppConfigWithUpdateUserStep(bool isMandatory)
    {
        var appConfig = AppConfig();
        var updateUserStep = new ActionStep
        {
            StepOrder = UpdateUserStep.StepOrder,
            HttpVerb = UpdateUserStep.HttpVerb,
            EndPoint = UpdateUserStep.EndPoint,
            IsMandatory = isMandatory,
            UserAttributeSchemas = UpdateUserStep.UserAttributeSchemas
        };
        var edit = appConfig.Actions!.Single(a => a.ActionName == ActionNames.EDIT);
        var actions = appConfig.Actions!.ToList();
        actions[actions.IndexOf(edit)] = new Mapper.Domain.Application.Action
        {
            AppId = FatcaAppId,
            ActionName = ActionNames.EDIT,
            ActionTarget = ActionTargets.USER,
            ActionSteps = new List<ActionStep> { updateUserStep, UpdateRoleStep }
        };
        return new AppConfig
        {
            AppId = appConfig.AppId,
            AuthenticationDetails = appConfig.AuthenticationDetails,
            IntegrationMethodOutbound = appConfig.IntegrationMethodOutbound,
            Actions = actions
        };
    }

    /// <summary>CreateReplies, except UPDATE_USER fails as a FATCA business error (HTTP 200, status:false).</summary>
    private static Func<SentRequest, HttpResponseMessage> CreateRepliesWithFailingUpdateUser(params string[] existing) =>
        request => request.Url == UpdateEndpoint
                   && JObject.Parse(request.Body!).Value<string>("action") == "UPDATE_USER"
            ? Json(HttpStatusCode.OK, """{"status":false,"data":null,"message":"Invalid branch"}""")
            : CreateReplies(true, existing)(request);

    [Fact]
    public async Task Create_ExistingUser_OptionalEditStepFails_IsSkipped_AndLaterStepsRun()
    {
        var sut = CreateSut(out var sent, CreateRepliesWithFailingUpdateUser("testuser6"));

        var result = await RunCreateAsync(sut, User("testuser6", "FATCA_ROLE_TELLER"),
            AppConfigWithUpdateUserStep(isMandatory: false));

        Assert.Equal("testuser6", result!.Identifier);
        Assert.Equal(new[] { "getUsers", "UPDATE_USER", "UPDATE_USER_ROLE" }, Calls(sent));
    }

    [Fact]
    public async Task Create_ExistingUser_MandatoryEditStepFails_Throws()
    {
        var sut = CreateSut(out var sent, CreateRepliesWithFailingUpdateUser("testuser6"));

        await Assert.ThrowsAsync<HttpRequestException>(() => RunCreateAsync(sut,
            User("testuser6", "FATCA_ROLE_TELLER"), AppConfigWithUpdateUserStep(isMandatory: true)));
        Assert.Equal(new[] { "getUsers", "UPDATE_USER" }, Calls(sent));
    }

    [Fact]
    public async Task Create_ExistingActiveUser_UpdatesInsteadOfCreating()
    {
        var sut = CreateSut(out var sent, CreateReplies(true, "TestUser6"));

        var result = await RunCreateAsync(sut, User("testuser6", "FATCA_ROLE_TELLER"));

        Assert.Equal("TestUser6", result!.Identifier); // FATCA's spelling
        Assert.Equal(new[] { "getUsers", "UPDATE_USER", "UPDATE_USER_ROLE" }, Calls(sent));

        var updateUser = JObject.Parse(sent[1].Body!);
        Assert.Equal("TestUser6", updateUser.Value<string>("username"));
        Assert.Equal("Test", updateUser.Value<string>("firstName"));
        Assert.Equal("User6", updateUser.Value<string>("lastName"));
        Assert.False(updateUser.ContainsKey("roles"));

        var updateRole = JObject.Parse(sent[2].Body!);
        Assert.Equal(new[] { "FATCA_ROLE_TELLER" }, updateRole["roles"]!.Select(t => t.Value<string>()).ToArray());
    }

    [Fact]
    public async Task Create_ExistingDisabledUser_EnablesThenUpdates()
    {
        var sut = CreateSut(out var sent, CreateReplies(false, "testuser6"));

        await RunCreateAsync(sut, User("testuser6", "FATCA_ROLE_TELLER"));

        Assert.Equal(new[] { "getUsers", "testuser6/ENABLE_USER", "UPDATE_USER", "UPDATE_USER_ROLE" }, Calls(sent));
    }

    [Fact]
    public async Task Create_ExistingUserWithoutRoles_SkipsRoleUpdate()
    {
        var sut = CreateSut(out var sent, CreateReplies(true, "testuser6"));

        await RunCreateAsync(sut, User("testuser6"));

        Assert.Equal(new[] { "getUsers", "UPDATE_USER" }, Calls(sent));
    }

    [Fact]
    public async Task Create_OnlyPartialMatchInFatca_Creates()
    {
        var sut = CreateSut(out var sent, CreateReplies(true, "testuser60"));

        await RunCreateAsync(sut, User("testuser6", "FATCA_ROLE_TELLER"));

        Assert.Equal(new[] { "getUsers", "CREATE_USER" }, Calls(sent));
    }

    [Fact]
    public async Task Create_LookupFails_ThrowsWithoutCreating()
    {
        var sut = CreateSut(out var sent, request => request.Url == GetUsersEndpoint
            ? Json(HttpStatusCode.InternalServerError, "oops")
            : CreateReplies()(request));

        await Assert.ThrowsAsync<HttpRequestException>(() => RunCreateAsync(sut, User("testuser6")));
        Assert.Equal(new[] { "getUsers" }, Calls(sent));
    }

    [Fact]
    public async Task Create_EmptyUsername_ThrowsWithoutCallingFatca()
    {
        var sut = CreateSut(out var sent, CreateReplies());

        await Assert.ThrowsAsync<InvalidOperationException>(() => RunCreateAsync(sut, User(userName: null)));
        Assert.Empty(sent);
    }

    [Fact]
    public async Task Create_StatusFalse_Throws()
    {
        var sut = CreateSut(out _, request => request.Url == GetUsersEndpoint
            ? CreateReplies()(request)
            : Json(HttpStatusCode.OK, """{"status":false,"data":null,"message":"Branch not found"}"""));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => RunCreateAsync(sut, User("testuser6")));
        Assert.Contains("Branch not found", ex.Message);
    }

    [Fact]
    public async Task Create_AfterExistingUserHandled_LaterCreateStepIsSkipped()
    {
        var sut = CreateSut(out var sent, CreateReplies(true, "testuser6"));
        var appConfig = AppConfig();

        await RunCreateAsync(sut, User("testuser6"), appConfig);
        var callsAfterFirst = sent.Count;

        var second = await sut.ProvisionAsync(new JObject { ["username"] = "testuser6" }, FatcaAppId, appConfig,
            new ActionStep { StepOrder = 2, HttpVerb = HttpVerbs.POST, EndPoint = UpdateEndpoint }, "corr-1");

        Assert.Null(second);
        Assert.Equal(callsAfterFirst, sent.Count);
    }

    #endregion
}
