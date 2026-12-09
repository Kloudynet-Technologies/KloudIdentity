using KN.KloudIdentity.Mapper.Domain.Mapping;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using KN.KloudIdentity.Mapper.MapperCore.User;
using KN.KloudIdentity.Mapper.Domain.Application;
using KN.KloudIdentity.Mapper.MapperCore;
using KN.KloudIdentity.Mapper.Infrastructure.ExternalAPICalls.Abstractions;
using KN.KloudIdentity.Mapper.MapperCore.Outbound.CustomLogic;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.SCIM;
using Moq;
using Xunit;
using KN.KloudIdentity.Mapper.Infrastructure.ExternalAPIs.Abstractions;
using KN.KI.LogAggregator.Library.Abstractions;
using KN.KloudIdentity.Mapper.Domain;
using KN.KloudIdentity.Mapper.Infrastructure.Persistence.Abstractions;

namespace KN.KloudIdentity.MapperTests.MapperCore.User;

public class CreateUserV4Tests
{
    private readonly Mock<IAppConfigSnapshotRepository> _mockGetFullAppConfigQuery = new();
    private readonly Mock<IIntegrationBaseFactory> _mockIntegrationFactory = new();
    private readonly Mock<IOutboundPayloadProcessor> _mockOutboundPayloadProcessor = new();
    private readonly Mock<IKloudIdentityLogger> _mockLogger = new();
    private readonly Mock<IOptions<AppSettings>> _mockOptions = new();
    private readonly Mock<IReplaceResourceV2> _mockReplaceResourceV2 = new();
    private readonly Mock<IServiceProvider> _mockServiceProvider = new();
    private readonly Mock<IAzureStorageManager> _mockAzureStorageManager = new();
    private readonly Mock<ITenantContext> _mockTenantContext = new();

    private readonly AppSettings _appSettings = new AppSettings
    {
        UserMigration = new UserMigrationOptions
        {
            AppFeatureEnabledMap = new Dictionary<string, bool> { { "app1", true }, { "app2", false } },
            AppCorrelationPropertyMap = new Dictionary<string, string> { { "app1", "UserName" } }
        }
    };

    private CreateUserV4 CreateSut(bool withAzureStorageManager = false)
    {

        _mockTenantContext.Setup(x => x.TenantId).Returns("tenant1");
        _mockOptions.Setup(x => x.Value).Returns(_appSettings);
        _mockAzureStorageManager.Setup(x => x.GetUserMigrationDataAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(new UserMigrationData("partition", "migratedId", "testuser"));
        if (withAzureStorageManager)
        {
            _mockServiceProvider.Setup(x => x.GetService(typeof(IAzureStorageManager)))
                .Returns(_mockAzureStorageManager.Object);
        }
        else
        {
            _mockServiceProvider.Setup(x => x.GetService(typeof(IAzureStorageManager))).Returns(null);
        }

        var mockIntegration = new Mock<IIntegrationBaseV2>();
        mockIntegration
            .Setup(x => x.ValidatePayloadAsync(It.IsAny<object>(), It.IsAny<AppConfig>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns((object obj, AppConfig config, string s, CancellationToken ct) =>
                Task.FromResult<(bool, string[])>((true, Array.Empty<string>())));

        _mockIntegrationFactory
            .Setup(x => x.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>()))
            .Returns(mockIntegration.Object);

        return new CreateUserV4(
            _mockGetFullAppConfigQuery.Object,
            _mockIntegrationFactory.Object,
            _mockOutboundPayloadProcessor.Object,
            _mockLogger.Object,
            _mockOptions.Object,
            _mockReplaceResourceV2.Object,
            _mockServiceProvider.Object,
            _mockTenantContext.Object
        );
    }

    [Fact]
    public async Task ExecuteAsync_REST_Flow_UserMigrationDisabled_CallsMultistep()
    {
        // Arrange
        var appId = "app1";
        var tenantId = "tenant1";
        var correlationId = "corr-123";
        var user = new Core2EnterpriseUser() { UserName = "testuser" };
        var appConfig = new AppConfig
        {
            AppId = appId,
            AppName = "TestApp",
            IsEnabled = true,
            IntegrationMethodOutbound = IntegrationMethods.REST,
            Actions = new List<Mapper.Domain.Application.Action>
            {
                new Mapper.Domain.Application.Action
                {
                    AppId = appId,
                    ActionName = ActionNames.CREATE,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep>
                    {
                        new ActionStep
                        {
                            ActionId = 1,
                            StepOrder = 1,
                            HttpVerb = HttpVerbs.POST,
                            EndPoint = "/users",
                            IsMandatory = true
                        },
                        new ActionStep
                        {
                            ActionId = 1,
                            StepOrder = 2,
                            HttpVerb = HttpVerbs.PUT,
                            EndPoint = "/users/{0}/confirm",
                            IsMandatory = true
                        }
                    }
                }
            },
            AuthenticationDetails = new { }
        };

        _mockTenantContext.Setup(x => x.TenantId).Returns(tenantId);
        _mockGetFullAppConfigQuery.Setup(x => x.GetAppConfigByAppIdAsync(tenantId, appId, It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        _mockOptions.Setup(x => x.Value).Returns(new AppSettings
        {
            UserMigration = new UserMigrationOptions
            {
                AppFeatureEnabledMap = new Dictionary<string, bool> { { appId, false } }
            }
        });
        var sut = CreateSut(true);
        // Act
        var result = await sut.ExecuteAsync(user, appId, correlationId);
        // Assert
        Assert.NotNull(result);
        Assert.Equal(user.UserName, result.UserName);
        Assert.Equal(user.Identifier, result.Identifier);
    }

    [Fact]
    public async Task ExecuteAsync_NonREST_Flow_UserMigrationDisabled_CallsGenericLogic()
    {
        // Arrange
        var appId = "app2";
        var correlationId = "corr-123";
        var user = new Core2EnterpriseUser() { UserName = "testuser" };
        var appConfig = new AppConfig
        {
            AppId = appId,
            AppName = "TestApp",
            IsEnabled = true,
            IntegrationMethodOutbound = IntegrationMethods.SQL,
            UserURIs = new List<UserURIs>
            {
                new UserURIs
                {
                    AppId = appId, BaseUrl = "http://localhost", Post = new Uri("http://localhost/post"),
                    Get = new Uri("http://localhost/get")
                }
            },
            AuthenticationDetails = new { },
            UserAttributeSchemas = new List<KN.KloudIdentity.Mapper.Domain.Mapping.AttributeSchema>()
        };
        _mockGetFullAppConfigQuery.Setup(x => x.GetAppConfigByAppIdAsync("tenant1", appId, It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        _mockOptions.Setup(x => x.Value).Returns(new AppSettings
        {
            UserMigration = new UserMigrationOptions
            {
                AppFeatureEnabledMap = new Dictionary<string, bool> { { appId, false } }
            }
        });
        var sut = CreateSut();
        var appConfigField = typeof(CreateUserV4).GetField("_appConfig",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        appConfigField.SetValue(sut, appConfig);
        // Act
        var result = await sut.ExecuteAsync(user, appId, correlationId);
        // Assert
        Assert.NotNull(result);
        Assert.Equal(user.UserName, result.UserName);
        Assert.Equal(user.Identifier, result.Identifier);
    }

    [Fact]
    public async Task ExecuteAsync_UserMigrationEnabled_NoMigrationData_ProceedsWithCreation()
    {
        // Arrange
        var appId = "app1";
        var correlationId = "corr-123";
        var user = new Core2EnterpriseUser() { UserName = "testuser" };
        var appConfig = new AppConfig
        {
            AppId = appId,
            AppName = "TestApp",
            IsEnabled = true,
            IntegrationMethodOutbound = IntegrationMethods.SQL,
            UserURIs = new List<UserURIs>
            {
                new UserURIs
                {
                    AppId = appId, BaseUrl = "http://localhost", Post = new Uri("http://localhost/post"),
                    Get = new Uri("http://localhost/get")
                }
            },
            AuthenticationDetails = new { },
            UserAttributeSchemas = new List<KN.KloudIdentity.Mapper.Domain.Mapping.AttributeSchema>()
        };
        _mockGetFullAppConfigQuery.Setup(x => x.GetAppConfigByAppIdAsync("tenant1", appId, It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        _mockOptions.Setup(x => x.Value).Returns(_appSettings);
        _mockAzureStorageManager.Setup(x => x.GetUserMigrationDataAsync(appId, It.IsAny<string>()))
            .ReturnsAsync((UserMigrationData)null);
        var sut = CreateSut(withAzureStorageManager: true);
        var appConfigField = typeof(CreateUserV4).GetField("_appConfig",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        appConfigField.SetValue(sut, appConfig);
        // Act
        var result = await sut.ExecuteAsync(user, appId, correlationId);
        // Assert
        Assert.NotNull(result);
    }

    [Fact]
    public async Task ExecuteAsync_UserMigrationEnabled_MigrationDataFound_ReplacesUser()
    {
        // Arrange
        var appId = "app1";
        var correlationId = "corr-123";
        var user = new Core2EnterpriseUser() { UserName = "testuser" };
        var appConfig = new AppConfig
        {
            AppId = appId,
            AppName = "TestApp",
            IsEnabled = true,
            IntegrationMethodOutbound = IntegrationMethods.SQL,
            UserURIs = new List<UserURIs>
            {
                new UserURIs
                {
                    AppId = appId, BaseUrl = "http://localhost", Post = new Uri("http://localhost/post"),
                    Get = new Uri("http://localhost/get")
                }
            },
            AuthenticationDetails = new { },
            UserAttributeSchemas = new List<KN.KloudIdentity.Mapper.Domain.Mapping.AttributeSchema>()
        };
        _mockGetFullAppConfigQuery.Setup(x => x.GetAppConfigByAppIdAsync("tenant1", appId, It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        _mockOptions.Setup(x => x.Value).Returns(_appSettings);
        var migrationData = new UserMigrationData("partition", "migratedId", "corr");
        _mockAzureStorageManager.Setup(x => x.GetUserMigrationDataAsync(appId, It.IsAny<string>()))
            .ReturnsAsync(migrationData);
        _mockReplaceResourceV2.Setup(x => x.ReplaceAsync(It.IsAny<Core2EnterpriseUser>(), appId, correlationId))
            .Returns(Task.CompletedTask);
        var sut = CreateSut(withAzureStorageManager: true);
        var appConfigField = typeof(CreateUserV4).GetField("_appConfig",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        appConfigField.SetValue(sut, appConfig);
        // Act
        var result = await sut.ExecuteAsync(user, appId, correlationId);
        // Assert
        Assert.NotNull(result);
        Assert.Equal("migratedId", result.Identifier);
    }

    [Fact]
    public async Task ExecuteAsync_UserMigrationEnabled_AzureStorageManagerNull_ProceedsWithCreation()
    {
        // Arrange
        var appId = "app1";
        var correlationId = "corr-123";
        var user = new Core2EnterpriseUser() { UserName = "testuser" };
        var appConfig = new AppConfig
        {
            AppId = appId,
            AppName = "TestApp",
            IsEnabled = true,
            IntegrationMethodOutbound = IntegrationMethods.SQL,
            UserURIs = new List<UserURIs>
            {
                new UserURIs
                {
                    AppId = appId, BaseUrl = "http://localhost", Post = new Uri("http://localhost/post"),
                    Get = new Uri("http://localhost/get")
                }
            },
            AuthenticationDetails = new { },
            UserAttributeSchemas = new List<KN.KloudIdentity.Mapper.Domain.Mapping.AttributeSchema>()
        };
        _mockGetFullAppConfigQuery.Setup(x => x.GetAppConfigByAppIdAsync("tenant1", appId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(appConfig);
        _mockOptions.Setup(x => x.Value).Returns(_appSettings);
        var sut = CreateSut(withAzureStorageManager: false);
        var appConfigField = typeof(CreateUserV4).GetField("_appConfig",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        appConfigField?.SetValue(sut, appConfig);
        // Act
        var result = await sut.ExecuteAsync(user, appId, correlationId);
        // Assert
        Assert.NotNull(result);
    }

    [Fact]
    public async Task ExecuteAsync_UserMigrationEnabled_CorrelationPropertyValueNull_ThrowsArgumentException()
    {
        // Arrange
        var appId = "app1";
        var correlationId = "corr-123";
        var user = new Core2EnterpriseUser() { };
        var appConfig = new AppConfig
        {
            AppId = appId,
            AppName = "TestApp",
            IsEnabled = true,
            IntegrationMethodOutbound = IntegrationMethods.SQL,
            UserURIs = new List<UserURIs>
            {
                new UserURIs
                {
                    AppId = appId, BaseUrl = "http://localhost", Post = new Uri("http://localhost/post"),
                    Get = new Uri("http://localhost/get")
                }
            },
            AuthenticationDetails = new { },
            UserAttributeSchemas = new List<KN.KloudIdentity.Mapper.Domain.Mapping.AttributeSchema>()
        };
        _mockGetFullAppConfigQuery.Setup(x => x.GetAppConfigByAppIdAsync("tenant1", appId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(appConfig);
        _mockOptions.Setup(x => x.Value).Returns(_appSettings);
        var sut = CreateSut(withAzureStorageManager: true);
        var appConfigField = typeof(CreateUserV4).GetField("_appConfig",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        appConfigField.SetValue(sut, appConfig);
        // Simulate PropertyAccessorCacheUtil.GetPropertyValue returns null by not setting the property on user
        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(() => sut.ExecuteAsync(user, appId, correlationId));
    }

    [Fact]
    public async Task ExecuteAsync_REST_SkipsFailedStepAndContinues_WhenStepIsNotMandatory()
    {
        // Arrange
        var step1 = new ActionStep { StepOrder = 1, IsMandatory = false, UserAttributeSchemas = new List<AttributeSchema>() };
        var step2 = new ActionStep { StepOrder = 2, IsMandatory = true, UserAttributeSchemas = new List<AttributeSchema>() };
        var appConfig = new AppConfig
        {
            AppId = "app1",
            AuthenticationDetails = null!,
            Actions = new List<Mapper.Domain.Application.Action>
            {
                new Mapper.Domain.Application.Action
                {
                    ActionName = ActionNames.CREATE,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep> { step1, step2 }
                }
            },
            IntegrationMethodOutbound = IntegrationMethods.REST
        };
        var integration = new Mock<IIntegrationBaseV2>();
        integration.Setup(x => x.ValidatePayloadAsync(It.IsAny<object>(), It.IsAny<AppConfig>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<(bool, string[])>((true, Array.Empty<string>())));
        integration.Setup(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<string>(), appConfig, step1, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("step 1 failed"));
        integration.Setup(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Core2EnterpriseUser { Identifier = "fromStep2" });
        _mockGetFullAppConfigQuery.Setup(x => x.GetAppConfigByAppIdAsync("tenant1", "app1", It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        _mockOptions.Setup(x => x.Value).Returns(new AppSettings
        {
            UserMigration = new UserMigrationOptions { AppFeatureEnabledMap = new Dictionary<string, bool> { { "app1", false } } }
        });
        var user = new Core2EnterpriseUser { UserName = "testuser" };

        var sut = CreateSut();
        _mockOptions.Setup(x => x.Value).Returns(new AppSettings { UserMigration = new UserMigrationOptions { AppFeatureEnabledMap = new Dictionary<string, bool> { { "app1", false } } } });
        _mockIntegrationFactory.Setup(x => x.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>())).Returns(integration.Object);

        // Act
        var result = await sut.ExecuteAsync(user, "app1", "corr1");

        // Assert
        integration.Verify(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("fromStep2", result.Identifier);
    }

    [Fact]
    public async Task ExecuteAsync_REST_Throws_WhenStepIsMandatory()
    {
        // Arrange
        var step1 = new ActionStep { StepOrder = 1, IsMandatory = true, UserAttributeSchemas = new List<AttributeSchema>() };
        var step2 = new ActionStep { StepOrder = 2, IsMandatory = true, UserAttributeSchemas = new List<AttributeSchema>() };
        var appConfig = new AppConfig
        {
            AppId = "app1",
            AuthenticationDetails = null!,
            Actions = new List<Mapper.Domain.Application.Action>
            {
                new Mapper.Domain.Application.Action
                {
                    ActionName = ActionNames.CREATE,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep> { step1, step2 }
                }
            },
            IntegrationMethodOutbound = IntegrationMethods.REST
        };
        var integration = new Mock<IIntegrationBaseV2>();
        integration.Setup(x => x.ValidatePayloadAsync(It.IsAny<object>(), It.IsAny<AppConfig>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<(bool, string[])>((true, Array.Empty<string>())));
        integration.Setup(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<string>(), appConfig, step1, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("step 1 failed"));
        integration.Setup(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Core2EnterpriseUser { Identifier = "fromStep2" });
        _mockGetFullAppConfigQuery.Setup(x => x.GetAppConfigByAppIdAsync("tenant1", "app1", It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        _mockOptions.Setup(x => x.Value).Returns(new AppSettings
        {
            UserMigration = new UserMigrationOptions { AppFeatureEnabledMap = new Dictionary<string, bool> { { "app1", false } } }
        });
        var user = new Core2EnterpriseUser { UserName = "testuser" };

        var sut = CreateSut();
        _mockOptions.Setup(x => x.Value).Returns(new AppSettings { UserMigration = new UserMigrationOptions { AppFeatureEnabledMap = new Dictionary<string, bool> { { "app1", false } } } });
        _mockIntegrationFactory.Setup(x => x.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>())).Returns(integration.Object);

        // Act
        await Xunit.Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(user, "app1", "corr1"));

        // Assert
        integration.Verify(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_REST_Throws_WhenMandatoryFlagIsNull()
    {
        // Arrange
        var step1 = new ActionStep { StepOrder = 1, IsMandatory = null, UserAttributeSchemas = new List<AttributeSchema>() };
        var step2 = new ActionStep { StepOrder = 2, IsMandatory = true, UserAttributeSchemas = new List<AttributeSchema>() };
        var appConfig = new AppConfig
        {
            AppId = "app1",
            AuthenticationDetails = null!,
            Actions = new List<Mapper.Domain.Application.Action>
            {
                new Mapper.Domain.Application.Action
                {
                    ActionName = ActionNames.CREATE,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep> { step1, step2 }
                }
            },
            IntegrationMethodOutbound = IntegrationMethods.REST
        };
        var integration = new Mock<IIntegrationBaseV2>();
        integration.Setup(x => x.ValidatePayloadAsync(It.IsAny<object>(), It.IsAny<AppConfig>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<(bool, string[])>((true, Array.Empty<string>())));
        integration.Setup(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<string>(), appConfig, step1, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("step 1 failed"));
        integration.Setup(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Core2EnterpriseUser { Identifier = "fromStep2" });
        _mockGetFullAppConfigQuery.Setup(x => x.GetAppConfigByAppIdAsync("tenant1", "app1", It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        _mockOptions.Setup(x => x.Value).Returns(new AppSettings
        {
            UserMigration = new UserMigrationOptions { AppFeatureEnabledMap = new Dictionary<string, bool> { { "app1", false } } }
        });
        var user = new Core2EnterpriseUser { UserName = "testuser" };

        var sut = CreateSut();
        _mockOptions.Setup(x => x.Value).Returns(new AppSettings { UserMigration = new UserMigrationOptions { AppFeatureEnabledMap = new Dictionary<string, bool> { { "app1", false } } } });
        _mockIntegrationFactory.Setup(x => x.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>())).Returns(integration.Object);

        // Act
        await Xunit.Assert.ThrowsAsync<InvalidOperationException>(() => sut.ExecuteAsync(user, "app1", "corr1"));

        // Assert
        integration.Verify(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Regression: with user migration enabled, a create that falls back (no migration row / no storage)
    // must run the multistep CREATE steps for REST apps, not the generic path that sends an empty payload.
    private (Mock<IIntegrationBaseV2> integration, ActionStep step, AppConfig appConfig) ArrangeRestMigrationApp()
    {
        var step = new ActionStep { StepOrder = 1, IsMandatory = true, UserAttributeSchemas = new List<AttributeSchema>() };
        var appConfig = new AppConfig
        {
            AppId = "app1",
            AuthenticationDetails = null!,
            Actions = new List<Mapper.Domain.Application.Action>
            {
                new Mapper.Domain.Application.Action
                {
                    ActionName = ActionNames.CREATE,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep> { step }
                }
            },
            IntegrationMethodOutbound = IntegrationMethods.REST
        };
        var integration = new Mock<IIntegrationBaseV2>();
        integration.Setup(x => x.ValidatePayloadAsync(It.IsAny<object>(), It.IsAny<AppConfig>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult<(bool, string[])>((true, Array.Empty<string>())));
        integration.Setup(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<string>(), appConfig, step, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Core2EnterpriseUser { Identifier = "created-by-step" });
        _mockGetFullAppConfigQuery.Setup(x => x.GetAppConfigByAppIdAsync("tenant1", "app1", It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        _mockOptions.Setup(x => x.Value).Returns(_appSettings); // app1 migration enabled
        return (integration, step, appConfig);
    }

    [Fact]
    public async Task ExecuteAsync_REST_UserMigrationEnabled_NoMigrationData_RunsMultistepNotGeneric()
    {
        var (integration, step, appConfig) = ArrangeRestMigrationApp();
        var sut = CreateSut(withAzureStorageManager: true);
        // After CreateSut: it registers a default migration row that would otherwise override this.
        _mockAzureStorageManager.Setup(x => x.GetUserMigrationDataAsync("app1", It.IsAny<string>()))
            .ReturnsAsync((UserMigrationData)null);
        _mockIntegrationFactory.Setup(x => x.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>())).Returns(integration.Object);

        var result = await sut.ExecuteAsync(new Core2EnterpriseUser { UserName = "testuser" }, "app1", "corr1");

        integration.Verify(x => x.ProvisionAsync(It.IsAny<object>(), "app1", appConfig, step, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        integration.Verify(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<AppConfig>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("created-by-step", result.Identifier);
    }

    [Fact]
    public async Task ExecuteAsync_REST_UserMigrationEnabled_StorageNotConfigured_RunsMultistepNotGeneric()
    {
        var (integration, step, appConfig) = ArrangeRestMigrationApp();
        var sut = CreateSut(withAzureStorageManager: false);
        _mockIntegrationFactory.Setup(x => x.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>())).Returns(integration.Object);

        var result = await sut.ExecuteAsync(new Core2EnterpriseUser { UserName = "testuser" }, "app1", "corr1");

        integration.Verify(x => x.ProvisionAsync(It.IsAny<object>(), "app1", appConfig, step, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        integration.Verify(x => x.ProvisionAsync(It.IsAny<object>(), It.IsAny<AppConfig>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("created-by-step", result.Identifier);
    }
}
