using System.Threading.Tasks;
using Xunit;

namespace AegisAC.Tests;

public class UtilsTests
{
	[Fact]
	public void ConsoleLog_UnknownBraceTag_DoesNotHang()
	{
		// A player named "{TA} Bob" used to spin the game thread forever.
		var write = Task.Run(() => Utils.ConsoleLog("{red}[AegisAC] {default}{TA} Bob {\"message\": 1}"));
		Assert.True(write.Wait(2000), "ConsoleLog did not return");
	}
}
