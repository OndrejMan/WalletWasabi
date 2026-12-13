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
