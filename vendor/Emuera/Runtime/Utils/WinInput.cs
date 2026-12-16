using System;
using System.Runtime.InteropServices;

namespace MinorShift.Emuera.Runtime.Utils;

internal sealed class WinInput
{
	[DllImport("user32.dll", EntryPoint = "GetKeyState")]
	private static extern short GetKeyStateWin32(int nVirtKey);

	public static short GetKeyState(int nVirtKey)
	{
		if (!OperatingSystem.IsWindows())
			return 0;
		try
		{
			return GetKeyStateWin32(nVirtKey);
		}
		catch
		{
			return 0;
		}
	}
}
