using System;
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
}
