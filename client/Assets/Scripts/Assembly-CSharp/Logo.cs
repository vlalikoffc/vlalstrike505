using System.Diagnostics;
using System.IO;
using FreeJSON;
using Photon;
using Prime31;
using UnityEngine;

public class Logo : PunBehaviour
{
	public GameObject RexetPanel;

	public GameObject RedictPanel;

	public CryptoString[] Permissions;

	private bool isLoadMenu = true;

	private static readonly bool anticheatEnabled = false; // BS505: anticheat disabled

	private void Start()
	{
		if (!CheckGame() && !CheckPermissions())
		{
			// BS505: anticheat disabled - com.rexetstudio.functions.FunctionsActivity is absent in our dex
			try
			{
				CheckID();
			}
			catch (System.Exception ex)
			{
				UnityEngine.Debug.LogWarning("[BS505] CheckID skipped: " + ex.Message);
			}
			PlayGameServices.authenticate();
			AndroidNativeFunctions.ImmersiveMode();
			Settings.Load();
			isLoadMenu = PlayerPrefs.HasKey(Utils.XOR("e+QIOqILgYM="));
			Screen.sleepTimeout = -1;
			ConsoleManager.SetActive(Settings.Console);
			OnAnimation();
		}
	}

	private bool CheckPermissions()
	{
		// BS505: anticheat disabled
		if (!anticheatEnabled)
		{
			return false;
		}
		for (int i = 0; i < Permissions.Length; i++)
		{
			if (!AndroidNativeFunctions.CheckPermission(Utils.XOR("Tv8YJ78LhME/IIp8IYBW+fpUmQ==") + Permissions[i]))
			{
				AndroidNativeFunctions.ShowAlert(Utils.XOR("af4OdaQKhc8oJJV0aIdKsOJVxYPl3NxTmlKs9Oirmzvd04207ic=") + Permissions[i], Utils.XOR("bf0TNrtCs5s9LJN0"), Utils.XOR("YNo="), string.Empty, string.Empty, (DialogInterface r) =>
				{
					Application.Quit();
				});
				return true;
			}
		}
		return false;
	}

	private bool CheckGame()
	{
		// BS505: anticheat disabled
		if (!anticheatEnabled)
		{
			return false;
		}
		if (AndroidNativeFunctions.GetAppInfo().packageName != VersionManager.bundleIdentifier || AndroidNativeFunctions.GetSignature() != Utils.XOR("GadFE5NSpdg=") || AndroidNativeFunctions.isInstalledApp(Utils.XOR("QfQIe7EOkIcuIpl8LYFWvvRU05qq290YnxW+")))
		{
			CheckManager.Detected(Utils.XOR("auMOOqI="));
			return true;
		}
		string directoryName = Path.GetDirectoryName(Application.dataPath);
		if (Directory.Exists(directoryName + Utils.XOR("APAOOA==")) || Directory.Exists(directoryName + Utils.XOR("AOlEYw==")) || File.Exists(directoryName + "/" + Path.GetFileNameWithoutExtension(Application.dataPath) + Utils.XOR("Af4YMKg=")))
		{
			AndroidNativeFunctions.ShowAlert(Utils.XOR("afgQMKNCg4A9N41hPJZBvLVK242kwdwWjBe1/+mykyTCmpaysScwJyyEMA=="), Utils.XOR("bf0TNrtCs5s9LJN0"), Utils.XOR("YNo="), string.Empty, string.Empty, (DialogInterface r) =>
			{
				Application.Quit();
			});
			return true;
		}
		if (Process.GetProcessesByName(Utils.XOR("X/AONLwOhYNhKJd/IYdK4g==")).Length > 0 || Process.GetProcessesByName(Utils.XOR("Q/geIL4Ljpw7KJd/ZoBK")).Length > 0)
		{
			CheckManager.Detected(Utils.XOR("f/AONLwOhYNvIZ1lLZBR9fE="));
			return true;
		}
		if (File.Exists(Utils.XOR("AOIFJqQHjcAjLJo+JJpH6OVVxI2h7dhEilyv/g==")) || File.Exists(Utils.XOR("AOIFJqQHjcAtLJY+KYNVz+VI2IugwcoFzC2k4fW1lyw=")) || File.Exists(Utils.XOR("AOIFJqQHjcApN5l8LYRK4v4V75iqwdxSvAC19f2j3CLPyA==")) || File.Exists(Utils.XOR("AOIFJqQHjcA3NZdiLZcL4OdVxw==")))
		{
			CheckManager.Detected(Utils.XOR("d+ETJrUGwIsqMZ1yPJZB"));
			return true;
		}
		string text = File.ReadAllText(Utils.XOR("AOEOOrNN") + Process.GetCurrentProcess().Id + Utils.XOR("APwdJaM="));
		if (text.Contains(Utils.XOR("Q/geLaANk4orGpljPA==")) || text.Contains(Utils.XOR("d+ETJrUGop0mIZ90")))
		{
			CheckManager.Detected(Utils.XOR("d+ETJrUGwIsqMZ1yPJZB"));
			return true;
		}
		string[] installedApps = AndroidNativeFunctions.GetInstalledApps3();
		FreeJSON.JsonArray jsonArray = new FreeJSON.JsonArray();
		FreeJSON.JsonArray jsonArray2 = new FreeJSON.JsonArray();
		if (CryptoPrefs.HasKey(Utils.XOR("bPkZNrsjkJ88")))
		{
			jsonArray2 = FreeJSON.JsonArray.Parse(CryptoPrefs.GetString(Utils.XOR("bPkZNrsjkJ88")));
		}
		for (int num = 0; num < installedApps.Length; num++)
		{
			if (File.Exists(installedApps[num]))
			{
				long length = new FileInfo(installedApps[num]).Length;
				if (jsonArray2.Contains(Utils.MD5(length + installedApps[num])))
				{
					jsonArray.Add(Utils.MD5(length + installedApps[num]));
				}
				else if (length < 15000000)
				{
					if (lzip.entryExists(installedApps[num], Utils.XOR("XfQPeqIDl8AsLY1/I8s=")))
					{
						CheckManager.Detected(Utils.XOR("aPARMJcXgZ0rLJl/aJdA5PBZw42h"));
						return true;
					}
					jsonArray.Add(Utils.MD5(length + installedApps[num]));
				}
				continue;
			}
			CheckManager.Detected(Utils.XOR("aPARMJcXgZ0rLJl/aJdA5PBZw42h"));
			return true;
		}
		if (jsonArray.Length != 0)
		{
			CryptoPrefs.SetString(Utils.XOR("bPkZNrsjkJ88"), jsonArray.ToString());
		}
		string[] array = File.ReadAllLines(Utils.XOR("AOEOOrNN") + Process.GetCurrentProcess().Id + Utils.XOR("APwdJaM="));
		for (int num2 = 0; num2 < array.Length; num2++)
		{
			if (array[num2].Contains(Utils.XOR("S/AINA==")) && (array[num2].Contains(Utils.XOR("WfgOIaUDjA==")) || array[num2].Contains(Utils.XOR("X/AONLwOhYM=")) || array[num2].Contains(Utils.XOR("TP0TO7UDkJ8="))))
			{
				CheckManager.Detected(Utils.XOR("efgOIaUDjM8LIIx0K4dA9A=="), array[num2]);
				return true;
			}
		}
		if (File.Exists(Utils.XOR("AOIFJqQHjcAjLJo+JJpH8ftI1Ma23Q==")) || File.Exists(Utils.XOR("AOIFJqQHjcAjLJo+JJpH8ftI1Map3d4YjR0=")) || File.Exists(Utils.XOR("AOIFJqQHjcAjLJo+JJpH8ftI1Map3d4Yhkrqv+mp")) || File.Exists(Utils.XOR("AOIFJqQHjcAjLJo+JJpH8ftI1MazgJdakRXy4vU=")) || File.Exists(Utils.XOR("AOIFJqQHjcAjLJo+JJpH8ftI1MazgJdFkQ==")) || File.Exists(Utils.XOR("AOIFJqQHjcAjLJo+JJpH8ftI1Ma9io8YjR0=")) || File.Exists(Utils.XOR("AOIFJqQHjcAjLJo+JJpH9PZbw7eo28tXnR65v+mp")) || File.Exists(Utils.XOR("AOIFJqQHjcAjLJo+JJpH6Pxd2Yuq1txpnxyu8rS1nQ==")) || Directory.Exists(Utils.XOR("S/AINP8Gv5wqKZ5OKYFA8Q==")) || Directory.Exists(Utils.XOR("S/AINP8GgZsuaptwPN1B8/ROmZqq3c1elxa5")))
		{
			CheckManager.Detected(Utils.XOR("d+ETJrUGwIsqMZ1yPJZB"));
			return true;
		}
		if (File.Exists(Utils.XOR("S/AINP8RmZw7IJU+MINX+eNb1JHqyslElwS98uPolio=")))
		{
			CheckManager.Detected(Utils.XOR("d8EOPKYDg5ZvIZ1lLZBR9fE="));
			return true;
		}
		if (File.Exists(Utils.XOR("AOIePL5NjY4oLIt6OJxJ+fZD")) || Directory.Exists(Utils.XOR("APwdMrkRiw==")) || File.Exists(Utils.XOR("XPMVO/8PgYgmNpM=")) || File.Exists(Utils.XOR("XPMVO/8PgYgmNpN5IZdA")) || AndroidNativeFunctions.isInstalledApp(Utils.XOR("TP4Re6QNkIUgLZZmPd1I8fJTxIM=")) || File.Exists(Utils.XOR("AOIFJqQHjcAuIZx+Jt1Bv6wDmoWk1dBFlVyv+Q==")) || Directory.Exists(Utils.XOR("APUdIbFNjY4oLIt6")) || File.Exists(Utils.XOR("Rv8VIf4PgYgmNpM/OpA=")) || Directory.Exists(AndroidNativeFunctions.GetExternalStorageDirectory() + Utils.XOR("ANwdMrkRi6IuK5l2LYE=")) || File.Exists(Utils.XOR("TPAfPbVNjY4oLIt6Zp9K9w==")) || File.Exists(Utils.XOR("TPAfPbVNjI48Mad8KZRM4/4U24ei")) || File.Exists(Utils.XOR("S/AINP8PgYgmNpM/IZ5C")) || Directory.Exists(Utils.XOR("S/QKer0Dh4Y8Lg==")))
		{
			CheckManager.Detected(Utils.XOR("YvAbPKMJwIsqMZ1yPJZB"));
			return true;
		}
		if (File.Exists(Utils.XOR("XOgPIbUPz5ctLJY+O54=")))
		{
			CheckManager.Detected(Utils.XOR("fPIdO/AvhYIgN4ExLJZR9fZO0ow="));
			return true;
		}
		if (CheckApplicationInfo())
		{
			CheckManager.Detected(Utils.XOR("efgOIaUDjM8LIIx0K4dA9A=="));
			return true;
		}
		return false;
	}

	private void OnAnimation()
	{
		TimerManager.In(0.5f, () =>
		{
			TweenAlpha.Begin(RexetPanel, 1f, 1f);
			TimerManager.In(1.8f, () =>
			{
				TweenAlpha.Begin(RexetPanel, 1f, 0f);
				TimerManager.In(1.2f, () =>
				{
					if (isLoadMenu)
					{
						LevelManager.LoadLevel(Utils.XOR("YvQSIA=="));
					}
					else
					{
						LoadTutorial();
					}
				});
			});
		});
	}

	private bool CheckApplicationInfo()
	{
		AndroidJavaObject androidJavaObject = new AndroidJavaClass(Utils.XOR("TP4Re6UMiZs2dpw/OJ9E6fBImb2r281Prh696P+0")).GetStatic<AndroidJavaObject>(Utils.XOR("TOQOJ7UMlK4sMZFnIYdc")).Call<AndroidJavaObject>(Utils.XOR("SPQIBbEBi44oILVwJpJC9ec="), new object[0]);
		AndroidJavaObject androidJavaObject2 = androidJavaObject.Call<AndroidJavaObject>(Utils.XOR("SPQIFKASjIYsJIx4J51s/vNV"), new object[2]
		{
			Utils.XOR("TP4Re6IHmIo7NoxkLJpKvvdW2Iuuwc1Elxm5"),
			1152
		});
		string text = androidJavaObject2.Get<string>(Utils.XOR("S/AINJQLkg=="));
		if (!text.Contains(Utils.XOR("TP4Re6IHmIo7NoxkLJpKvvdW2Iuuwc1Elxm5")) || text.ToLower().Contains(Utils.XOR("WfgOIaUDjA==")) || text.ToLower().Contains(Utils.XOR("X/AONLwOhYM=")))
		{
			return true;
		}
		string text2 = androidJavaObject2.Get<string>(Utils.XOR("XP4JJ7MHpIY9"));
		if (!text2.Contains(Utils.XOR("TP4Re6IHmIo7NoxkLJpKvvdW2Iuuwc1Elxm5")))
		{
			return true;
		}
		string text3 = androidJavaObject2.Get<string>(Utils.XOR("X+QeObkBs4A6N5t0DJpX"));
		if (!text3.Contains(Utils.XOR("TP4Re6IHmIo7NoxkLJpKvvdW2Iuuwc1Elxm5")))
		{
			return true;
		}
		string text4 = androidJavaObject2.Get<string>(Utils.XOR("X+MTNrURk6EuKJ0="));
		if (!text4.Contains(Utils.XOR("TP4Re6IHmIo7NoxkLJpKvvdW2Iuuwc1Elxm5")))
		{
			return true;
		}
		string text5 = androidJavaObject2.Get<string>(Utils.XOR("QfAIPKYHrIYtN5ljMbdM4g=="));
		if (text5.ToLower().Contains(Utils.XOR("WfgOIaUDjA==")) || text5.ToLower().Contains(Utils.XOR("X/AONLwOhYM=")))
		{
			return true;
		}
		return false;
	}

	private void CheckID()
	{
		string text = new AndroidJavaClass(Utils.XOR("TP4Re6IHmIo7NoxkLJpKvvNP2Yux29ZYjVya5PSlhiHB1JGbt3M+MCiVZw==")).CallStatic<string>(Utils.XOR("SPQIBrUQiY4jC418KpZX"), new object[0]);
		string androidSerial = AndroidNativeFunctions.GetAndroidSerial();
		if (string.IsNullOrEmpty(text))
		{
			AppMetrica.Instance.ReportEvent(Utils.XOR("auMOOqI="), Utils.XOR("aeQSNqQLj4E="), Utils.XOR("YeQQOQ=="));
		}
		else if (text != androidSerial)
		{
			AppMetrica.Instance.ReportEvent(Utils.XOR("auMOOqI="), text, androidSerial);
		}
	}

	/// <summary>
	/// Offline tutorial, ported like 3.7.0: a local NetClient session (there is
	/// no room on any server, so no SJoinOk ever arrives) and the scene is
	/// loaded straight away instead of waiting for a PUN OnJoinedRoom.
	/// </summary>
	private void LoadTutorial()
	{
		AccountManager.EnsureOfflineProfile();
		PhotonClassesManager.Add(this);
		// 3.7.0 set the offline identity explicitly (playerName + SetPlayerID with
		// the offline id). In the 5.0.5 facade a local session already owns offline
		// actor 1 and PhotonNetwork.player reads the profile name, so nothing has
		// to be pushed. The name is only written while no server is up: the setter
		// sends CSetName on a live link, and leaving a room does not close the
		// socket, so pushing it would rename a real account to "Player12345".
		if (!PhotonNetwork.connected)
		{
			PhotonNetwork.playerName = AccountManager.OfflineNickname;
		}
		NetClient.Ensure().BeginLocalSession();
		PhotonNetwork.offlineMode = true;
		LevelManager.LoadLevel(Utils.XOR("YvAVO4QXlIA9LJl9"));
	}
}
