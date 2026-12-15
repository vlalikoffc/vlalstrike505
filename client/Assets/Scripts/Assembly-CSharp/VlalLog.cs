using System;
using System.IO;
using System.Text;
using UnityEngine;

/// <summary>
/// File log of the client, with a hard size limit and one rotated backup.
///
/// Differences from the 3.7.0 copy that was moved "as is": the device line is
/// written only when diagnostics are switched on, nothing is sent to the
/// server unless diagnostics are on, the CDiag rate is capped, and the file
/// rotates instead of growing without a bound (a phone log that reaches tens
/// of megabytes silently fills the player's storage).
/// </summary>
public static class VlalLog
{
	private const long MaxBytes = 512 * 1024;
	private const float DiagInterval = 0.5f;

	private static readonly object Sync = new object();
	private static StreamWriter Writer;
	private static string Path;
	private static string BackupPath;
	private static long Written;
	private static bool Started;
	private static float _nextDiagAt;

	/// <summary>
	/// True when the player switched diagnostics on (PlayerPrefs "vlal.diag").
	/// CDiag packets and the device line exist only in that mode: a normal
	/// session must not ship hardware details to the server.
	/// </summary>
	public static bool DiagEnabled { get; private set; }

	public static string DeviceInfo = "";

	public static void Init()
	{
		if (Started)
		{
			return;
		}
		Started = true;
		DiagEnabled = PlayerPrefs.GetInt(NetProtocol.DiagPrefsKey, 0) == 1;
		try
		{
			Path = System.IO.Path.Combine(Application.persistentDataPath, "vlal-log.txt");
			BackupPath = System.IO.Path.Combine(Application.persistentDataPath, "vlal-log.old.txt");
			OpenWriter();
		}
		catch (Exception)
		{
			Writer = null;
		}
		try
		{
			Application.logMessageReceived += OnUnityLog;
		}
		catch (Exception)
		{
		}
		try
		{
			AppDomain.CurrentDomain.UnhandledException += OnUnhandled;
		}
		catch (Exception)
		{
		}
		Info("=== start " + Application.version + " proto v" + NetProtocol.Version + " diag=" + DiagEnabled + " ===");
		if (DiagEnabled)
		{
			try
			{
				DeviceInfo = "device=" + SystemInfo.deviceModel + " os=" + SystemInfo.operatingSystem +
					" mem=" + SystemInfo.systemMemorySize + " cores=" + SystemInfo.processorCount +
					" gfx=" + SystemInfo.graphicsDeviceName + " gmem=" + SystemInfo.graphicsMemorySize +
					" screen=" + Screen.width + "x" + Screen.height;
				Info(DeviceInfo);
			}
			catch (Exception)
			{
			}
		}
		try
		{
			Application.lowMemory += OnLowMemory;
		}
		catch (Exception)
		{
		}
	}

	/// <summary>Switches diagnostics at runtime and remembers the choice.</summary>
	public static void SetDiag(bool enabled)
	{
		DiagEnabled = enabled;
		PlayerPrefs.SetInt(NetProtocol.DiagPrefsKey, enabled ? 1 : 0);
		PlayerPrefs.Save();
		Info("diag=" + enabled);
	}

	private static void OpenWriter()
	{
		FileInfo info = new FileInfo(Path);
		if (info.Exists && info.Length > MaxBytes)
		{
			// One backup, overwritten: the old log is kept for the previous
			// session only, it is never allowed to pile up.
			if (File.Exists(BackupPath))
			{
				File.Delete(BackupPath);
			}
			File.Move(Path, BackupPath);
		}
		Writer = new StreamWriter(Path, true, Encoding.UTF8);
		Writer.AutoFlush = true;
		Written = File.Exists(Path) ? new FileInfo(Path).Length : 0;
	}

	private static void Rotate()
	{
		try
		{
			if (Writer != null)
			{
				Writer.Flush();
				Writer.Dispose();
				Writer = null;
			}
			OpenWriter();
		}
		catch (Exception)
		{
			Writer = null;
		}
	}

	public static void SendDeviceInfo()
	{
		// Called from the handshake. Empty by default on purpose.
		if (!DiagEnabled)
		{
			return;
		}
		Info("dev " + DeviceInfo);
	}

	private static void OnLowMemory()
	{
		Info("LOW-MEMORY");
	}

	private static void OnUnhandled(object sender, UnhandledExceptionEventArgs e)
	{
		Info("UNHANDLED " + e.ExceptionObject);
	}

	private static void OnUnityLog(string message, string stack, LogType type)
	{
		if (type == LogType.Log)
		{
			return;
		}
		Info("[" + type + "] " + message + (string.IsNullOrEmpty(stack) ? "" : "\n" + stack));
	}

	public static void Info(string message)
	{
		string line = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + message;
		lock (Sync)
		{
			try
			{
				if (Writer != null)
				{
					Writer.WriteLine(line);
					Written += line.Length + Environment.NewLine.Length;
					if (Written >= MaxBytes)
					{
						Rotate();
					}
				}
			}
			catch (Exception)
			{
			}
		}
		if (!DiagEnabled)
		{
			return;
		}
		try
		{
			float now = Time.unscaledTime;
			if (now < _nextDiagAt)
			{
				return;
			}
			_nextDiagAt = now + DiagInterval;
			NetClient client = NetClient.Instance;
			if (client != null)
			{
				client.Diag(message);
			}
		}
		catch (Exception)
		{
		}
	}

	public static void Flush()
	{
		lock (Sync)
		{
			try
			{
				if (Writer != null)
				{
					Writer.Flush();
				}
			}
			catch (Exception)
			{
			}
		}
	}
}
