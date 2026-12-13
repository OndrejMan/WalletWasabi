using System.Threading;
using System.Threading.Tasks;
using WalletWasabi.Services;
using Xunit;

namespace WalletWasabi.Tests.UnitTests.Services;

public class MailboxProcessorTests
{
	[Fact]
	public void CompletionRequiresStart()
	{
		using var processor = new MailboxProcessor<int>("test", (_, _) => Task.CompletedTask);
		Assert.Throws<InvalidOperationException>(() => { _ = processor.Completion; });
	}

	[Fact]
	public async Task CompletionWaitsForCleanupAfterDisposalAsync()
	{
		var token = TestContext.Current.CancellationToken;
		var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var processor = new MailboxProcessor<int>("test", async (_, stoppingToken) =>
		{
			started.SetResult();
			await release.Task;
			stoppingToken.ThrowIfCancellationRequested();
		});
		processor.Start();
		var completion = processor.Completion;
		await started.Task.WaitAsync(TimeSpan.FromSeconds(5), token);

		processor.Dispose();
		Assert.False(completion.IsCompleted);
		release.SetResult();
		await completion.WaitAsync(TimeSpan.FromSeconds(5), token);
		Assert.Same(completion, processor.Completion);
	}

	[Fact]
	public async Task CompletionPropagatesProcessingFailureAsync()
	{
		var failure = new InvalidOperationException("Processing failed.");
		using var processor = new MailboxProcessor<int>("test", (_, _) => Task.FromException(failure));
		processor.Start();

		Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => processor.Completion));
	}

	[Fact]
	public async Task CancellationBeforeStartSkipsProcessingAsync()
	{
		using var processor = new MailboxProcessor<int>("test", (_, _) => throw new InvalidOperationException("Unexpected start."),
			cancellationToken: new CancellationToken(canceled: true));
		processor.Start();

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.Completion);
	}
}
