using System;
using System.Collections.Generic;
using System.Linq;
using Lingarr.Contracts.Models;
using Lingarr.Contracts.Translation;
using Lingarr.Server.Models.FileSystem;
using System.Threading;
using System.Threading.Tasks;
using Lingarr.Core.Data;
using Lingarr.Core.Entities;
using Lingarr.Core.Enum;
using Lingarr.Server.Interfaces.Services;
using Lingarr.Server.Interfaces.Services.Translation;
using Lingarr.Server.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lingarr.Server.Tests.Jobs;

public class TranslationJobTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Execute_WhenCancelled_PreservesProgressOnlyForHostShutdown(bool hostStopping)
    {
        var token = TestContext.Current.CancellationToken;
        var options = new DbContextOptionsBuilder<LingarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new LingarrDbContext(options);
        var request = new TranslationRequest
        {
            Title = "test", SourceLanguage = "en", TargetLanguage = "pt-BR",
            MediaType = MediaType.Movie, Status = TranslationStatus.InProgress, JobId = "existing-job"
        };
        db.TranslationRequests.Add(request);
        db.TranslationRequestLines.Add(new TranslationRequestLine
        {
            TranslationRequest = request, Position = 1, Source = "Hello", Target = "Olá"
        });
        await db.SaveChangesAsync(token);
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        var requestService = new Mock<ITranslationRequestService>();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(l => l.ApplicationStopping).Returns(hostStopping ? stopping.Token : CancellationToken.None);
        var job = new TranslationJob(
            NullLogger<TranslationJob>.Instance, Mock.Of<ISettingService>(), db,
            Mock.Of<IProgressService>(), Mock.Of<ISubtitleService>(), Mock.Of<IScheduleService>(),
            Mock.Of<IStatisticsService>(), Mock.Of<ITranslationServiceFactory>(),
            Mock.Of<ITranslationServiceInstanceService>(), requestService.Object,
            Mock.Of<ITranslationRequestEventService>(), Mock.Of<IPromptContextService>(), lifetime.Object);

        await job.Execute(request, stopping.Token);

        Assert.Equal(hostStopping ? TranslationStatus.InProgress : TranslationStatus.Cancelled, request.Status);
        Assert.Equal(hostStopping, request.CompletedAt is null);
        Assert.Equal("Olá", (await db.TranslationRequestLines.SingleAsync(token)).Target);
        requestService.Verify(s => s.ClearMediaHash(It.IsAny<TranslationRequest>()), hostStopping ? Times.Never() : Times.Once());
    }
    [Fact]
    public async Task Execute_WhenShutdownStartsDuringTranslation_DoesNotWritePartialOutput()
    {
        var token = TestContext.Current.CancellationToken;
        await using var db = new LingarrDbContext(new DbContextOptionsBuilder<LingarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var request = new TranslationRequest
        {
            Title = "test", SourceLanguage = "en", TargetLanguage = "pt-BR", MediaType = MediaType.Movie,
            Status = TranslationStatus.InProgress, JobId = "existing-job", SubtitleToTranslate = "/test.en.srt"
        };
        db.TranslationRequests.Add(request);
        await db.SaveChangesAsync(token);
        using var stopping = new CancellationTokenSource();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(l => l.ApplicationStopping).Returns(stopping.Token);
        var settings = new Mock<ISettingService>();
        settings.Setup(s => s.GetSettings(It.IsAny<IEnumerable<string>>()))
            .ReturnsAsync((IEnumerable<string> keys) => keys.ToDictionary(k => k, _ => "false"));
        var requests = new Mock<ITranslationRequestService>();
        requests.Setup(s => s.UpdateTranslationRequest(request, TranslationStatus.InProgress, It.IsAny<string?>()))
            .ReturnsAsync(request);
        var subtitles = new Mock<ISubtitleService>();
        subtitles.Setup(s => s.ReadSubtitles(request.SubtitleToTranslate)).ReturnsAsync([
            new SubtitleItem { Position = 1, Lines = ["Hello"], PlaintextLines = ["Hello"] },
            new SubtitleItem { Position = 2, Lines = ["World"], PlaintextLines = ["World"] }
        ]);
        var provider = new Mock<ITranslationService>();
        provider.Setup(s => s.GetLanguagePair("en", "pt-BR", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LanguagePair { Source = "en", Target = "pt-BR", Tier = MatchTier.Exact });
        provider.Setup(s => s.TranslateAsync(It.IsAny<string>(), "en", "pt-BR",
                It.IsAny<List<string>?>(), It.IsAny<List<string>?>(), It.IsAny<CancellationToken>()))
            .Callback(() => stopping.Cancel()).ReturnsAsync("Olá");
        var instances = new Mock<ITranslationServiceInstanceService>();
        instances.Setup(s => s.GetInstances()).ReturnsAsync([
            new TranslationServiceInstance { Provider = "test", Name = "test" }
        ]);
        var factory = new Mock<ITranslationServiceFactory>();
        factory.Setup(s => s.CreateTranslationServices(It.IsAny<IReadOnlyList<TranslationServiceInstance>>()))
            .Returns([new TranslationServiceEntry("test", provider.Object, null)]);
        var job = new TranslationJob(NullLogger<TranslationJob>.Instance, settings.Object, db,
            Mock.Of<IProgressService>(), subtitles.Object, Mock.Of<IScheduleService>(),
            Mock.Of<IStatisticsService>(), factory.Object, instances.Object, requests.Object,
            Mock.Of<ITranslationRequestEventService>(), Mock.Of<IPromptContextService>(), lifetime.Object);

        await job.Execute(request, stopping.Token);

        Assert.True(stopping.IsCancellationRequested);
        subtitles.Verify(s => s.WriteSubtitles(It.IsAny<string>(), It.IsAny<List<SubtitleItem>>(), It.IsAny<bool>()), Times.Never);
        Assert.Equal(TranslationStatus.InProgress, request.Status);
    }

}
