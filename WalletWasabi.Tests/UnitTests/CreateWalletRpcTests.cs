using System;
using System.IO;
using System.Threading.Tasks;
using WalletWasabi.Blockchain.Keys;
using WalletWasabi.Client;
using WalletWasabi.Client.Configuration;
using WalletWasabi.Client.Rpc;
using WalletWasabi.CoinJoinProfiles;
using Xunit;

namespace WalletWasabi.Tests.UnitTests;

[Collection("Serial unit tests collection")]
public class CreateWalletRpcTests
{
	[Fact]
	public async Task CreateWalletPersistsRegTestAnonScoreTargetAsync()
	{
		const string variable = "WASABI_ANON_SCORE_TARGET";
		var previous = Environment.GetEnvironmentVariable(variable);
		var directory = Directory.CreateTempSubdirectory();
		try
		{
			var config = new Config(PersistentConfigManager.DefaultRegTestConfig, []);
			await using var global = new Global(directory.FullName, config);
			var service = new WasabiJsonRpcService(global);
			var defaultTarget = PrivacyProfiles.DefaultProfile.AnonScoreTarget;

			CheckTarget("CustomWallet", "35", 35);
			CheckTarget("DefaultWallet", null, defaultTarget);
			CheckTarget("InvalidWallet", "invalid", defaultTarget);

			void CheckTarget(string name, string? value, int expected)
			{
				Environment.SetEnvironmentVariable(variable, value);
				service.CreateWallet(name, "");

				var path = global.WalletManager.WalletDirectories.GetWalletFilePaths(name);
				Assert.Equal(expected, KeyManager.FromFile(path).AnonScoreTarget);
			}
		}
		finally
		{
			Environment.SetEnvironmentVariable(variable, previous);
			directory.Delete(recursive: true);
		}
	}
}
