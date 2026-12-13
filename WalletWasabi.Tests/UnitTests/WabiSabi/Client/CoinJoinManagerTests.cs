using System.Collections.Concurrent;
using System.Threading.Tasks;
using WalletWasabi.Tests.UnitTests.Wallets;
using WalletWasabi.Wallets;
using Xunit;
using static WalletWasabi.WabiSabi.Client.CoinJoin.Manager.CoinJoinManager;

namespace WalletWasabi.Tests.UnitTests.WabiSabi.Client;

public class CoinJoinManagerTests
{
	[Fact]
	public async Task CancelDuringDelayAsync()
	{
		var wallet = new WalletBuilder().Build();
		var starts = new ConcurrentDictionary<WalletId, TrackedAutoStart>();
		var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var original = new TrackedAutoStart(false, false, wallet, TestContext.Current.CancellationToken, entry =>
		{
			var task = RestartAsync(starts, wallet, entry, false, () => throw new InvalidOperationException("Unexpected restart."));
			waiting.SetResult();
			return task;
		});
		Assert.True(starts.TryAdd(wallet.WalletId, original));
		original.Start();
		await waiting.Task.WaitAsync(TestContext.Current.CancellationToken);

		Assert.False(original.Task.IsCompleted);
		Assert.True(TryRemoveTrackedAutoStart(starts, wallet.WalletId));
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original.Task);
		Assert.Empty(starts);
	}
}
