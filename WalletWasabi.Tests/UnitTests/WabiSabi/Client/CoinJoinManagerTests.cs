using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WalletWasabi.Services;
using WalletWasabi.Tests.Helpers;
using WalletWasabi.Tests.UnitTests.Wallets;
using WalletWasabi.WabiSabi.Client.Banning;
using WalletWasabi.WabiSabi.Client.CoinJoin.Manager;
using WalletWasabi.WabiSabi.Client.StatusChangedEvents;
using WalletWasabi.Wallets;
using Xunit;
using static WalletWasabi.WabiSabi.Client.CoinJoin.Manager.CoinJoinManager;

namespace WalletWasabi.Tests.UnitTests.WabiSabi.Client;

public class CoinJoinManagerTests
{
	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	public async Task StopWhileSchedulingRestartAsync(int stopAfterStarts)
	{
		using var wallet = new WalletBuilder().Build();
		Assert.True(wallet.TryLogin(""));
		using var prison = CoordinatorPrison.CreateOrLoadFromFile(Common.GetWorkDir());
		using var manager = new CoinJoinManager(
			() => Task.FromResult<IEnumerable<WalletWasabi.Wallets.Wallet>>([wallet]), null!, null!,
			new CoinJoinConfiguration(new Uri("https://coordinator.invalid"), "test", 1, 1, false),
			null!, prison, null!, new EventBus()) { RestartDelay = TimeSpan.Zero };
		var token = TestContext.Current.CancellationToken;
		var timeout = TimeSpan.FromSeconds(10);
		var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var starts = 0;
		manager.StatusChanged += (_, e) =>
		{
			switch (e)
			{
				case StartedEventArgs:
					starts++;
					break;
				case WalletStartedCoinJoinEventArgs when starts == stopAfterStarts:
					// An empty wallet fails before contacting the coordinator. This notification
					// occurs after the stop check but before the restart is registered.
					manager.RequestCoinJoinStop(wallet);
					break;
				case WalletStoppedCoinJoinEventArgs:
					stopped.TrySetResult();
					break;
			}
		};

		await manager.StartAsync(token);
		try
		{
			manager.RequestCoinJoinStart(wallet, wallet, stopWhenAllMixed: false, overridePlebStop: false);
			await stopped.Task.WaitAsync(timeout, token);
		}
		finally
		{
			await manager.StopAsync(token).WaitAsync(timeout, token);
		}

		Assert.Equal(stopAfterStarts, starts);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task StopBeforeRestartStartsAsync(bool skipDelay)
	{
		var wallet = new WalletBuilder().Build();
		var starts = new ConcurrentDictionary<WalletId, TrackedAutoStart>();
		var restarted = false;
		var original = new TrackedAutoStart(false, false, wallet, TestContext.Current.CancellationToken,
			entry => RestartAsync(starts, wallet.WalletId, entry, skipDelay ? TimeSpan.Zero : TimeSpan.FromSeconds(30), () => restarted = true));
		Assert.True(starts.TryAdd(wallet.WalletId, original));

		// Stop and replace the registration before the original callback gets CPU time.
		Assert.True(TryRemoveTrackedAutoStart(starts, wallet.WalletId));
		using var replacement = new TrackedAutoStart(false, false, wallet, TestContext.Current.CancellationToken, _ => Task.CompletedTask);
		Assert.True(starts.TryAdd(wallet.WalletId, replacement));
		original.Start();

		if (skipDelay)
		{
			await original.Task;
		}
		else
		{
			await Assert.ThrowsAnyAsync<OperationCanceledException>(() => original.Task);
		}

		Assert.False(restarted);
		Assert.Same(replacement, starts[wallet.WalletId]);
	}

	[Fact]
	public async Task CancelDuringDelayAsync()
	{
		var wallet = new WalletBuilder().Build();
		var starts = new ConcurrentDictionary<WalletId, TrackedAutoStart>();
		var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var original = new TrackedAutoStart(false, false, wallet, TestContext.Current.CancellationToken, entry =>
		{
			var task = RestartAsync(starts, wallet.WalletId, entry, TimeSpan.FromSeconds(30), () => throw new InvalidOperationException("Unexpected restart."));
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

	[Fact]
	public async Task ImmediateRestartIsClaimedOnceByTheCommandHandlerAsync()
	{
		var wallet = new WalletBuilder().Build();
		var starts = new ConcurrentDictionary<WalletId, TrackedAutoStart>();
		var restarted = false;
		var original = new TrackedAutoStart(false, false, wallet, TestContext.Current.CancellationToken,
			entry => RestartAsync(starts, wallet.WalletId, entry, TimeSpan.Zero, () => restarted = true));
		Assert.True(starts.TryAdd(wallet.WalletId, original));
		original.Start();
		await original.Task;

		Assert.True(restarted);
		Assert.True(TryTakeRestart(starts, wallet.WalletId, original));
		Assert.False(TryTakeRestart(starts, wallet.WalletId, original));
		Assert.Empty(starts);
	}

	[Fact]
	public async Task StopWhilePreparingStartInvalidatesQueuedCommandAsync()
	{
		using var wallet = new WalletBuilder().Build();
		var id = wallet.WalletId;
		var starts = new ConcurrentDictionary<WalletId, TrackedAutoStart>();
		var token = TestContext.Current.CancellationToken;
		using var replacement = new TrackedAutoStart(false, false, wallet, token, _ => Task.CompletedTask);
		var original = new TrackedAutoStart(false, false, wallet, token, entry =>
			RestartAsync(starts, id, entry, TimeSpan.Zero, () =>
			{
				// Stop is processed while PostStart is selecting coins, before the old command arrives.
				Assert.True(TryRemoveTrackedAutoStart(starts, id));
				Assert.True(starts.TryAdd(id, replacement));
				return true;
			}));
		Assert.True(starts.TryAdd(id, original));
		original.Start();
		await original.Task;

		Assert.False(TryTakeRestart(starts, id, original));
		Assert.Same(replacement, starts[id]);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ParentCancellationClearsTheRegistrationAsync(bool skipDelay)
	{
		using var wallet = new WalletBuilder().Build();
		using var parent = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
		var starts = new ConcurrentDictionary<WalletId, TrackedAutoStart>();
		var original = new TrackedAutoStart(false, false, wallet, parent.Token, entry =>
			RestartAsync(starts, wallet.WalletId, entry, skipDelay ? TimeSpan.Zero : TimeSpan.FromSeconds(30), () => throw new InvalidOperationException("Unexpected restart.")));
		Assert.True(starts.TryAdd(wallet.WalletId, original));
		parent.Cancel();
		original.Start();
		await original.ObserveAsync(ex => Assert.Fail(ex.ToString()));

		Assert.Equal(!skipDelay, original.Task.IsCanceled);
		Assert.Empty(starts);
	}

	[Fact]
	public async Task CallbackFailureIsObservedAfterRemovalAsync()
	{
		using var wallet = new WalletBuilder().Build();
		var starts = new ConcurrentDictionary<WalletId, TrackedAutoStart>();
		var failure = new InvalidOperationException("Could not prepare start.");
		var errors = new List<Exception>();
		var original = new TrackedAutoStart(false, false, wallet, TestContext.Current.CancellationToken,
			entry => RestartAsync(starts, wallet.WalletId, entry, TimeSpan.Zero, () => throw failure));
		Assert.True(starts.TryAdd(wallet.WalletId, original));
		var observer = original.ObserveAsync(errors.Add);
		original.Start();
		await observer;

		Assert.Empty(starts);
		Assert.Same(failure, Assert.Single(errors));
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	public async Task ShutdownDrainsRestartsWithinTheCallersDeadlineAsync(bool stopWalletFirst, bool cancelWait)
	{
		using var wallet = new WalletBuilder().Build();
		var token = TestContext.Current.CancellationToken;
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
		var timeout = TimeSpan.FromSeconds(5);
		var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var manager = CreateManager(ready);
		await manager.StartAsync(token);
		await ready.Task.WaitAsync(timeout, token);

		using var restart = new TrackedAutoStart(false, false, wallet, token, _ => release.Task);
		using var registration = restart.Token.Register(() => canceled.TrySetResult());
		Assert.True(manager.TryRegisterRestart(wallet.WalletId, restart));
		try
		{
			if (stopWalletFirst)
			{
				manager.RequestCoinJoinStop(wallet);
				await canceled.Task.WaitAsync(timeout, token);
			}

			var stopping = manager.StopAsync(deadline.Token);
			await canceled.Task.WaitAsync(timeout, token);
			Assert.False(stopping.IsCompleted);
			if (cancelWait)
			{
				deadline.Cancel();
				await stopping.WaitAsync(timeout, token);
				Assert.False(manager.ExecuteTask!.IsCompleted);
			}

			release.SetResult();
			await stopping.WaitAsync(timeout, token);
			await manager.ExecuteTask!.WaitAsync(timeout, token);
			Assert.True(restart.Task.IsCompletedSuccessfully);
		}
		finally
		{
			release.TrySetResult();
		}
	}

	[Fact]
	public async Task ShutdownWaitsForRunningStopCommandAsync()
	{
		using var wallet = new WalletBuilder().Build();
		using var release = new ManualResetEventSlim();
		using var manager = CreateManager();
		var token = TestContext.Current.CancellationToken;
		var timeout = TimeSpan.FromSeconds(5);
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		manager.StatusChanged += (_, e) =>
		{
			if (e is WalletStoppedCoinJoinEventArgs)
			{
				entered.TrySetResult();
				if (release.Wait(timeout, token))
				{
					finished.TrySetResult();
				}
			}
		};

		await manager.StartAsync(token);
		using var restart = new TrackedAutoStart(false, false, wallet, token, _ => Task.CompletedTask);
		Assert.True(manager.TryRegisterRestart(wallet.WalletId, restart));
		await restart.Task.WaitAsync(timeout, token);

		// Posting can run the reader synchronously. Keep the test thread free to release the handler.
		var request = Task.Run(() => manager.RequestCoinJoinStop(wallet), token);
		try
		{
			await entered.Task.WaitAsync(timeout, token);
			var stopping = manager.StopAsync(token);
			Assert.False(stopping.IsCompleted);
			release.Set();
			await stopping.WaitAsync(timeout, token);
			Assert.True(finished.Task.IsCompletedSuccessfully);
		}
		finally
		{
			release.Set();
			await request.WaitAsync(timeout, token);
		}
	}

	[Fact]
	public async Task ShutdownImmediatelyAfterStartAsync()
	{
		using var manager = CreateManager();
		var token = TestContext.Current.CancellationToken;
		await manager.StartAsync(token);
		await manager.StopAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
		Assert.True(manager.ExecuteTask!.IsCompleted);
		Assert.False(manager.ExecuteTask.IsFaulted);
	}

	private static CoinJoinManager CreateManager(TaskCompletionSource? ready = null) =>
		new(() =>
		{
			ready?.TrySetResult();
			return Task.FromResult<IEnumerable<WalletWasabi.Wallets.Wallet>>([]);
		}, null!, null!, null!, null!, null!, null!, new EventBus());
}
