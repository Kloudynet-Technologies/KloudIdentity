using KN.KI.LogAggregator.Library;
using KN.KI.LogAggregator.Library.Abstractions;
using KN.KloudIdentity.Mapper.Domain.Application;
using KN.KloudIdentity.Mapper.Domain.Mapping;
using KN.KloudIdentity.Mapper.Infrastructure.ExternalAPIs.Abstractions;
using KN.KloudIdentity.Mapper.Infrastructure.Persistence.Abstractions;
using KN.KloudIdentity.Mapper.MapperCore;
using KN.KloudIdentity.Mapper.MapperCore.Outbound.CustomLogic;
using KN.KloudIdentity.Mapper.MapperCore.User;
using Microsoft.SCIM;
using Moq;

namespace KN.KloudIdentity.MapperTests.MapperCore.User;

public class DeleteUserV4Test
{
    private readonly Mock<IAppConfigSnapshotRepository> _mockGetFullAppConfigQuery = new();
    private readonly Mock<IIntegrationBaseFactory> _integrationBaseFactoryMock = new();
    private readonly Mock<IOutboundPayloadProcessor> _mockOutboundPayloadProcessor = new();
    private readonly Mock<IKloudIdentityLogger> _mockLogger = new();
    private readonly Mock<ITenantContext> _mockTenantContext = new();
    
    private DeleteUserV4 CreateSut(AppConfig? appConfig = null)
    {
        if (appConfig != null)
        {
            _mockGetFullAppConfigQuery.Setup(q => q.GetAppConfigByAppIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(appConfig);
        }

        return new DeleteUserV4(
            _mockGetFullAppConfigQuery.Object,
            _mockOutboundPayloadProcessor.Object,
            _integrationBaseFactoryMock.Object,
            _mockLogger.Object,
            _mockTenantContext.Object);
    }

    [Fact]
    public async Task DeleteAsync_ThrowsInvalidOperationException_WhenNoActionStepsFound()
    {
        // Arrange
        var appConfig = new AppConfig
        {
            AppId = "app1",
            Actions = new List<Mapper.Domain.Application.Action>(), // No actions
            AuthenticationDetails = null!,
            IntegrationMethodOutbound = IntegrationMethods.REST
        };

        var resourceIdentifier = new ResourceIdentifier { Identifier = "user1" };
        var sut = CreateSut(appConfig);
        _mockTenantContext.Setup(x => x.TenantId).Returns("tenant1");
        _mockGetFullAppConfigQuery.Setup(q => q.GetAppConfigByAppIdAsync("tenant1", "app1", It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        _integrationBaseFactoryMock.Setup(f => f.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>()))
            .Returns((IntegrationMethods method, string param) => Mock.Of<IIntegrationBaseV2>());

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sut.DeleteAsync(resourceIdentifier, "app1", "correlationId1"));
    }

    [Fact]
    public async Task DeleteAsync_ThrowsNotSupportedException_WhenIntegrationMethodNotSupported()
    {
        // Arrange
        var appConfig = new AppConfig
        {
            AppId = "app1",
            Actions = new List<Mapper.Domain.Application.Action>()
            {
                new Mapper.Domain.Application.Action
                {
                    ActionName = ActionNames.PATCH,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep> { new ActionStep { StepOrder = 1 } }
                }
            },
            AuthenticationDetails = null!,
            IntegrationMethodOutbound = (IntegrationMethods)999 // Unknown
        };
        _mockTenantContext.Setup(x => x.TenantId).Returns("tenant1");
        _mockGetFullAppConfigQuery.Setup(q => q.GetAppConfigByAppIdAsync("tenant1", "app1", It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        var sut = CreateSut();
        var user = new ResourceIdentifier { Identifier = "user1" };
        _integrationBaseFactoryMock.Setup(f => f.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>()))
            .Returns((IIntegrationBaseV2?)null);

        // Act & Assert
        await Xunit.Assert.ThrowsAsync<NotSupportedException>(() =>
            sut.DeleteAsync(user, "app1", "corr1"));
    }

    [Fact]
    public async Task DeleteAsync_ProcessesMultipleActionSteps()
    {
        // Arrange
        var actionStep1 = new ActionStep { StepOrder = 1, UserAttributeSchemas = new List<AttributeSchema>() };
        var actionStep2 = new ActionStep { StepOrder = 2, UserAttributeSchemas = new List<AttributeSchema>() };
        var appConfig = new AppConfig
        {
            AppId = "app1",
            AuthenticationDetails = null!,
            Actions = new List<Mapper.Domain.Application.Action>
            {
                new Mapper.Domain.Application.Action
                {
                    ActionName = ActionNames.DELETE,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep> { actionStep1, actionStep2 }
                }
            },
            IntegrationMethodOutbound = IntegrationMethods.REST
        };
        _mockTenantContext.Setup(x => x.TenantId).Returns("tenant1");
        _mockGetFullAppConfigQuery.Setup(q => q.GetAppConfigByAppIdAsync("tenant1", "app1", It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        _integrationBaseFactoryMock.Setup(f => f.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>()))
            .Returns((IntegrationMethods method, string param) => Mock.Of<IIntegrationBaseV2>());

        _mockLogger.Setup(l => l.CreateLogAsync(It.IsAny<CreateLogEntity>(), CancellationToken.None))
            .Returns(Task.CompletedTask);
        var sut = CreateSut();
        var user = new ResourceIdentifier { Identifier = "user1" };

        // Act
        await sut.DeleteAsync(user, "app1", "corr1");

        // Assert
        _mockLogger.Verify(
            l => l.CreateLogAsync(It.Is<CreateLogEntity>(e => e.CorrelationId == "corr1"), CancellationToken.None),
            Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_CompletesSuccessfully_WhenSetupForSuccess()
    {
        // Arrange
        var actionStep = new ActionStep { StepOrder = 1, UserAttributeSchemas = new List<AttributeSchema>() };
        var appConfig = new AppConfig
        {
            AppId = "app1",
            AuthenticationDetails = null!,
            Actions = new List<Mapper.Domain.Application.Action>
            {
                new Mapper.Domain.Application.Action
                {
                    ActionName = ActionNames.DELETE,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep> { actionStep }
                }
            },
            IntegrationMethodOutbound = IntegrationMethods.REST
        };
        _mockTenantContext.Setup(x => x.TenantId).Returns("tenant1");
        _mockGetFullAppConfigQuery.Setup(q => q.GetAppConfigByAppIdAsync("tenant1", "app1", It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        _integrationBaseFactoryMock.Setup(f => f.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>()))
            .Returns((IntegrationMethods method, string param) => Mock.Of<IIntegrationBaseV2>());

        _mockLogger.Setup(l => l.CreateLogAsync(It.IsAny<CreateLogEntity>(), CancellationToken.None))
            .Returns(Task.CompletedTask);
        var sut = CreateSut();
        var resourceIdentifier = new ResourceIdentifier { Identifier = "user1" };

        // Act
        var task = sut.DeleteAsync(resourceIdentifier, "app1", "corr1");
        await task;

        // Assert
        Assert.True(task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task DeleteAsync_SkipsFailedStepAndContinues_WhenStepIsNotMandatory()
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
                    ActionName = ActionNames.DELETE,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep> { step1, step2 }
                }
            },
            IntegrationMethodOutbound = IntegrationMethods.REST
        };
        _mockTenantContext.Setup(x => x.TenantId).Returns("tenant1");
        _mockGetFullAppConfigQuery.Setup(q => q.GetAppConfigByAppIdAsync("tenant1", "app1", It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        var integration = new Mock<IIntegrationBaseV2>();
        integration.Setup(i => i.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), appConfig, step1, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("step 1 failed"));
        integration.Setup(i => i.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _integrationBaseFactoryMock.Setup(f => f.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>()))
            .Returns(integration.Object);
        _mockLogger.Setup(l => l.CreateLogAsync(It.IsAny<CreateLogEntity>(), CancellationToken.None)).Returns(Task.CompletedTask);
        var user = new ResourceIdentifier { Identifier = "user1" };

        var sut = CreateSut();

        // Act
        await sut.DeleteAsync(user, "app1", "corr1");

        // Assert
        integration.Verify(i => i.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeleteAsync_Throws_WhenStepIsMandatory()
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
                    ActionName = ActionNames.DELETE,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep> { step1, step2 }
                }
            },
            IntegrationMethodOutbound = IntegrationMethods.REST
        };
        _mockTenantContext.Setup(x => x.TenantId).Returns("tenant1");
        _mockGetFullAppConfigQuery.Setup(q => q.GetAppConfigByAppIdAsync("tenant1", "app1", It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        var integration = new Mock<IIntegrationBaseV2>();
        integration.Setup(i => i.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), appConfig, step1, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("step 1 failed"));
        integration.Setup(i => i.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _integrationBaseFactoryMock.Setup(f => f.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>()))
            .Returns(integration.Object);
        _mockLogger.Setup(l => l.CreateLogAsync(It.IsAny<CreateLogEntity>(), CancellationToken.None)).Returns(Task.CompletedTask);
        var user = new ResourceIdentifier { Identifier = "user1" };

        var sut = CreateSut();

        // Act
        await Xunit.Assert.ThrowsAsync<InvalidOperationException>(() => sut.DeleteAsync(user, "app1", "corr1"));

        // Assert
        integration.Verify(i => i.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DeleteAsync_Throws_WhenMandatoryFlagIsNull()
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
                    ActionName = ActionNames.DELETE,
                    ActionTarget = ActionTargets.USER,
                    ActionSteps = new List<ActionStep> { step1, step2 }
                }
            },
            IntegrationMethodOutbound = IntegrationMethods.REST
        };
        _mockTenantContext.Setup(x => x.TenantId).Returns("tenant1");
        _mockGetFullAppConfigQuery.Setup(q => q.GetAppConfigByAppIdAsync("tenant1", "app1", It.IsAny<CancellationToken>())).ReturnsAsync(appConfig);
        var integration = new Mock<IIntegrationBaseV2>();
        integration.Setup(i => i.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), appConfig, step1, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("step 1 failed"));
        integration.Setup(i => i.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _integrationBaseFactoryMock.Setup(f => f.GetIntegration(It.IsAny<IntegrationMethods>(), It.IsAny<string>()))
            .Returns(integration.Object);
        _mockLogger.Setup(l => l.CreateLogAsync(It.IsAny<CreateLogEntity>(), CancellationToken.None)).Returns(Task.CompletedTask);
        var user = new ResourceIdentifier { Identifier = "user1" };

        var sut = CreateSut();

        // Act
        await Xunit.Assert.ThrowsAsync<InvalidOperationException>(() => sut.DeleteAsync(user, "app1", "corr1"));

        // Assert
        integration.Verify(i => i.DeleteAsync(It.IsAny<string>(), It.IsAny<string>(), appConfig, step2, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
