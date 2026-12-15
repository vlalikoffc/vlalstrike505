using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using CI.HttpClient;
using FreeJSON;
using UnityEngine;

public class AccountManager : MonoBehaviour
{
	private const string OfflineAccountIdKey = "BS505.OfflineAccountId";

	private const string OfflineAccountNameKey = "BS505.OfflineAccountName";

	private const string OfflineUnavailableMessage = "This account feature is unavailable in offline mode.";

	public AccountData Data = new AccountData();

	public CryptoString[] Links = new CryptoString[0];

	private string OldData;

	private static readonly bool anticheatEnabled = false; // BS505: anticheat disabled

	public static CryptoBool isConnect;

	public static CryptoString AccountID;

	public static AccountManager instance;

	/// <summary>
	/// True while the client has no account confirmed by a server: the local
	/// placeholder is in use and the online doors (Play, create, join) stay
	/// closed. It is derived from one boolean that only the server handshake
	/// flips, so a tutorial run cannot put the client back into "offline build".
	/// </summary>
	public static bool IsOfflineProfile
	{
		get
		{
			return !serverAccountKnown;
		}
	}

	/// <summary>Set once SHello confirmed the account. Never cleared in a session.</summary>
	private static bool serverAccountKnown;

	public static string OfflineNickname
	{
		get
		{
			EnsureOfflineProfile();
			return instance.Data.AccountName;
		}
	}

	public static string PlayerID
	{
		get
		{
			return AccountConvert.ConvertAccountID(AccountID, true);
		}
	}

	private void Awake()
	{
		if (instance == null)
		{
			instance = this;
			UnityEngine.Object.DontDestroyOnLoad(base.gameObject);
			EnsureOfflineProfile();
		}
		else
		{
			UnityEngine.Object.Destroy(base.gameObject);
		}
	}

	/// <summary>
	/// The server knows this account (SHello arrived): the build is not an
	/// offline-only build any more, so the online actions (Play, create, join)
	/// stop being refused with "unavailable in this offline build". Before this
	/// the flag was set once in Awake and never cleared, which is why the Play
	/// button could not open a room even when a server answered.
	/// </summary>
	public static void AttachOnlineAccount(string accountId, string accountName)
	{
		serverAccountKnown = true;
		isConnect = true;
		if (!string.IsNullOrEmpty(accountId))
		{
			AccountID = accountId;
		}
		if (instance != null)
		{
			if (instance.Data == null)
			{
				instance.Data = new AccountData();
			}
			// The name the server accepted is the name the rest of the client has
			// to compare against (GameManager validates it after the spawn).
			if (!string.IsNullOrEmpty(accountName))
			{
				instance.Data.AccountName = accountName;
			}
		}
	}

	public static void EnsureOfflineProfile()
	{
		// The offline profile is a placeholder for a build without a server. It
		// must never replace an account the server already confirmed: entering the
		// tutorial after an online session would otherwise rename the player, hand
		// the client a fake id and block the Play button again.
		if (serverAccountKnown && !string.IsNullOrEmpty(AccountID))
		{
			isConnect = true;
			return;
		}
		string accountId = PlayerPrefs.GetString(OfflineAccountIdKey, string.Empty);
		if (string.IsNullOrEmpty(accountId))
		{
			accountId = "local" + Guid.NewGuid().ToString("N").Substring(0, 16);
			PlayerPrefs.SetString(OfflineAccountIdKey, accountId);
		}
		string accountName = PlayerPrefs.GetString(OfflineAccountNameKey, string.Empty);
		if (string.IsNullOrEmpty(accountName))
		{
			accountName = "Player" + UnityEngine.Random.Range(10000, 100000);
			PlayerPrefs.SetString(OfflineAccountNameKey, accountName);
		}
		AccountID = accountId;
		isConnect = true;
		if (instance != null)
		{
			if (instance.Data == null)
			{
				instance.Data = new AccountData();
			}
			instance.Data.AccountName = accountName;
			instance.Data.Clan = string.Empty;
		}
		PlayerPrefs.Save();
	}

	public static void Init()
	{
		GameObject gameObject = new GameObject("AccountManager");
		gameObject.AddComponent<AccountManager>();
	}

	public static void Login(Action<bool> complete, Action<string> failed)
	{
		Login(AccountID, complete, failed);
	}

	public static void Login(string id, Action<bool> complete, Action<string> failed)
	{
		if (IsOfflineProfile)
		{
			if (failed != null)
			{
				failed(OfflineUnavailableMessage);
			}
			return;
		}
		AccountID = id;
		ServicePointManager.ServerCertificateValidationCallback = (RemoteCertificateValidationCallback)Delegate.Combine(ServicePointManager.ServerCertificateValidationCallback, (RemoteCertificateValidationCallback)((object o, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors) => true));
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject = new JsonObject();
		jsonObject.Add("i", AndroidNativeFunctions.GetAndroidID2());
		jsonObject.Add("e", AccountID);
		jsonObject.Add("p", AndroidGoogleSignIn.Account.Id);
		jsonObject.Add("v", VersionManager.bundleVersion);
		int key = UnityEngine.Random.Range(0, 9);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject.ToString(), GameSettings.instance.Keys[key], true));
		string uriString = string.Format(instance.Links[0], 1, arg, key);
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			if (r.IsSuccessStatusCode)
			{
				string data = r.Data;
				switch (data)
				{
				case "error":
					failed("Unknown error");
					break;
				case "register":
					complete(false);
					isConnect = false;
					break;
				case "ban":
					failed("Account Ban");
					// BS505: anticheat disabled - server ban reply no longer quits the app
					Debug.LogWarning("[BS505] account ban quit suppressed");
					break;
				case "deviceban":
					failed("Device Ban");
					// BS505: anticheat disabled - server ban reply no longer quits the app
					Debug.LogWarning("[BS505] device ban quit suppressed");
					break;
				case "oldversion":
					failed(Localization.Get("Old Version"));
					isConnect = false;
					break;
				default:
					data = Utils.XOR(data, GameSettings.instance.Keys[key], false);
					instance.Data = AccountConvert.Deserialize(data);
					if (!CheckVersion())
					{
						complete(true);
						isConnect = true;
						CheckAndroidEmulator();
						EventManager.Dispatch("AccountConnected");
					}
					else
					{
						failed(Localization.Get("Old Version"));
						isConnect = false;
					}
					break;
				}
			}
			else
			{
				failed(r.Exception.Message);
			}
		});
	}

	public static bool CheckVersion()
	{
		return Utils.CompareVersion(VersionManager.bundleVersion, instance.Data.GameVersion);
	}

	public static bool CheckAndroidEmulator()
	{
		// BS505: anticheat disabled
		if (!anticheatEnabled)
		{
			Debug.LogWarning("[BS505] emulator check suppressed");
			return false;
		}
		if (AndroidEmulatorDetector.isEmulator() && !CryptoPrefs.GetBool("AndroidEmulator", false))
		{
			TimerManager.In(0.2f, false, () =>
			{
				Application.Quit();
			});
			AndroidNativeFunctions.ShowToast("Android Emulator Detected");
			return true;
		}
		return false;
	}

	public static void Register(string playerName, Action complete, Action<string> failed)
	{
		if (IsOfflineProfile)
		{
			if (failed != null)
			{
				failed(OfflineUnavailableMessage);
			}
			return;
		}
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject = new JsonObject();
		jsonObject.Add("n", playerName);
		jsonObject.Add("e", AccountID);
		jsonObject.Add("i", AndroidNativeFunctions.GetAndroidID2());
		jsonObject.Add("p", AndroidGoogleSignIn.Account.Id);
		jsonObject.Add("v", VersionManager.bundleVersion);
		int key = UnityEngine.Random.Range(0, 9);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject.ToString(), GameSettings.instance.Keys[key], true));
		string uriString = string.Format(instance.Links[0], 2, arg, key);
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			if (r.IsSuccessStatusCode)
			{
				string data = r.Data;
				switch (data)
				{
				case "error":
					failed("Unknown error");
					break;
				case "busy":
					failed(Localization.Get("Name already taken"));
					break;
				case "deviceban":
					failed("Device Ban");
					// BS505: anticheat disabled - server ban reply no longer quits the app
					Debug.LogWarning("[BS505] device ban quit suppressed");
					break;
				default:
					data = Utils.XOR(data, GameSettings.instance.Keys[key], false);
					instance.Data = AccountConvert.Deserialize(data);
					complete();
					isConnect = true;
					CheckAndroidEmulator();
					EventManager.Dispatch("AccountConnected");
					break;
				}
			}
			else
			{
				failed(r.Exception.Message);
				isConnect = false;
			}
		});
	}

	public static void UpdateName(string newName, Action<string> complete, Action<string> failed)
	{
		if (IsOfflineProfile)
		{
			if (instance == null || instance.Data == null)
			{
				if (failed != null)
				{
					failed(OfflineUnavailableMessage);
				}
				return;
			}
			instance.Data.AccountName = newName;
			PlayerPrefs.SetString(OfflineAccountNameKey, newName);
			PlayerPrefs.Save();
			if (complete != null)
			{
				complete(newName);
			}
			EventManager.Dispatch("AccountUpdate");
			return;
		}
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject = new JsonObject();
		jsonObject.Add("s", instance.Data.Session);
		jsonObject.Add("n", newName);
		jsonObject.Add("e", AccountID);
		jsonObject.Add("p", AndroidGoogleSignIn.Account.Id);
		int key = UnityEngine.Random.Range(0, 9);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject.ToString(), GameSettings.instance.Keys[key], true));
		string uriString = string.Format(instance.Links[0], 3, arg, key);
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			if (r.IsSuccessStatusCode)
			{
				string data = r.Data;
				switch (data)
				{
				case "error":
					failed("Unknown error");
					break;
				case "busy":
					failed(Localization.Get("Name already taken"));
					break;
				case "nomoney":
					failed(Localization.Get("Not enough money"));
					break;
				case "session":
					failed(Localization.Get("Session error"));
					break;
				default:
				{
					data = Utils.XOR(data, GameSettings.instance.Keys[key], false);
					AccountData data2 = instance.Data;
					data2.Gold = (int)data2.Gold - (int)nValue.int100;
					complete(data);
					CheckAndroidEmulator();
					break;
				}
				}
			}
			else
			{
				failed(r.Exception.Message);
			}
		});
	}

	public static void UpdateData(Action failed)
	{
		UpdateData(failed, null);
	}

	public static void UpdateRound(JsonObject data, Action<string> complete, Action<string> failed)
	{
		if (IsOfflineProfile)
		{
			if (instance != null && instance.Data != null && data != null)
			{
				if (data.ContainsKey("x"))
				{
					instance.Data.XP = (int)instance.Data.XP + data.Get<int>("x");
				}
				if (data.ContainsKey("k"))
				{
					instance.Data.Kills = (int)instance.Data.Kills + data.Get<int>("k");
				}
				if (data.ContainsKey("d"))
				{
					instance.Data.Deaths = (int)instance.Data.Deaths + data.Get<int>("d");
				}
				if (data.ContainsKey("h"))
				{
					instance.Data.Headshot = (int)instance.Data.Headshot + data.Get<int>("h");
				}
			}
			if (complete != null)
			{
				complete(string.Empty);
			}
			return;
		}
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject = new JsonObject();
		jsonObject.Add("e", AccountID);
		jsonObject.Add("p", AndroidGoogleSignIn.Account.Id);
		jsonObject.Add("d", data);
		jsonObject.Add("s", instance.Data.Session);
		int key = UnityEngine.Random.Range(0, 6);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject.ToString(), GameSettings.instance.Keys[key], true));
		string uriString = string.Format(instance.Links[0], 4, arg, key);
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			if (r.IsSuccessStatusCode)
			{
				string data2 = r.Data;
				switch (data2)
				{
				case "error":
					failed("Unknown error");
					break;
				case "session":
					failed(Localization.Get("Session error"));
					break;
				default:
					data2 = Utils.XOR(data2, GameSettings.instance.Keys[key], false);
					instance.Data.UpdateData(data2);
					CheckAndroidEmulator();
					EventManager.Dispatch("AccountUpdate");
					break;
				}
			}
			else
			{
				failed(r.Exception.Message);
			}
		});
	}

	public static void BuyPlayerSkin(int id, BodyParts part, Action complete, Action<string> failed)
	{
		if (IsOfflineProfile)
		{
			if (failed != null)
			{
				failed(OfflineUnavailableMessage);
			}
			return;
		}
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject = new JsonObject();
		jsonObject.Add("e", AccountID);
		jsonObject.Add("p", AndroidGoogleSignIn.Account.Id);
		jsonObject.Add("s", instance.Data.Session);
		switch (part)
		{
		case BodyParts.Head:
			jsonObject.Add("h", id);
			break;
		case BodyParts.Body:
			jsonObject.Add("b", id);
			break;
		case BodyParts.Legs:
			jsonObject.Add("l", id);
			break;
		}
		int key = UnityEngine.Random.Range(0, 9);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject.ToString(), GameSettings.instance.Keys[key], true));
		string uriString = string.Format(instance.Links[1], 1, arg, key);
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			if (r.IsSuccessStatusCode)
			{
				string data = r.Data;
				switch (data)
				{
				case "error":
					failed("Unknown error");
					break;
				case "nomoney":
					failed(Localization.Get("Not enough money"));
					break;
				case "session":
					failed(Localization.Get("Session error"));
					break;
				default:
					data = Utils.XOR(data, GameSettings.instance.Keys[key], false);
					instance.Data.UpdateData(data);
					CheckAndroidEmulator();
					complete();
					EventManager.Dispatch("AccountUpdate");
					break;
				}
			}
			else
			{
				failed(r.Exception.Message);
			}
		});
	}

	public static void OpenSkinCase(int id, int price, Action<string> complete, Action<string> failed)
	{
		if (IsOfflineProfile)
		{
			if (failed != null)
			{
				failed(OfflineUnavailableMessage);
			}
			return;
		}
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject = new JsonObject();
		jsonObject.Add("e", AccountID);
		jsonObject.Add("p", AndroidGoogleSignIn.Account.Id);
		jsonObject.Add("s", instance.Data.Session);
		jsonObject.Add("i", id);
		int key = UnityEngine.Random.Range(0, 9);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject.ToString(), GameSettings.instance.Keys[key], true));
		string uriString = string.Format(instance.Links[1], 4, arg, key);
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			if (r.IsSuccessStatusCode)
			{
				string data = r.Data;
				switch (data)
				{
				case "error":
					failed("Unknown error");
					break;
				case "nomoney":
					failed(Localization.Get("Not enough money"));
					break;
				case "session":
					failed(Localization.Get("Session error"));
					break;
				case "gold":
				{
					CheckAndroidEmulator();
					complete(data);
					AccountData data3 = instance.Data;
					data3.Gold = (int)data3.Gold + 2;
					EventManager.Dispatch("AccountUpdate");
					break;
				}
				default:
				{
					data = Utils.XOR(data, GameSettings.instance.Keys[key], false);
					AccountData data2 = instance.Data;
					data2.Gold = (int)data2.Gold - price;
					instance.Data.UpdateData(data);
					CheckAndroidEmulator();
					complete(data);
					EventManager.Dispatch("AccountUpdate");
					break;
				}
				}
			}
			else
			{
				failed(r.Exception.Message);
			}
		});
	}

	public static void OpenStickerCase(int id, int price, Action<string> complete, Action<string> failed)
	{
		if (IsOfflineProfile)
		{
			if (failed != null)
			{
				failed(OfflineUnavailableMessage);
			}
			return;
		}
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject = new JsonObject();
		jsonObject.Add("e", AccountID);
		jsonObject.Add("p", AndroidGoogleSignIn.Account.Id);
		jsonObject.Add("s", instance.Data.Session);
		jsonObject.Add("i", id);
		int key = UnityEngine.Random.Range(0, 9);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject.ToString(), GameSettings.instance.Keys[key], true));
		string uriString = string.Format(instance.Links[1], 5, arg, key);
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			if (r.IsSuccessStatusCode)
			{
				string data = r.Data;
				switch (data)
				{
				case "error":
					failed("Unknown error");
					break;
				case "nomoney":
					failed(Localization.Get("Not enough money"));
					break;
				case "session":
					failed(Localization.Get("Session error"));
					break;
				default:
				{
					data = Utils.XOR(data, GameSettings.instance.Keys[key], false);
					AccountData data2 = instance.Data;
					data2.Gold = (int)data2.Gold - price;
					data = data.Replace("\"", string.Empty);
					SetStickers(int.Parse(data));
					CheckAndroidEmulator();
					complete(data);
					EventManager.Dispatch("AccountUpdate");
					break;
				}
				}
			}
			else
			{
				failed(r.Exception.Message);
			}
		});
	}

	public static void InAppPurchase(JsonObject purchase, Action<string> complete, Action<string> failed)
	{
		if (IsOfflineProfile)
		{
			if (failed != null)
			{
				failed(OfflineUnavailableMessage);
			}
			return;
		}
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject = new JsonObject();
		jsonObject.Add("e", AccountID);
		jsonObject.Add("p", AndroidGoogleSignIn.Account.Id);
		jsonObject.Add("s", instance.Data.Session);
		jsonObject.Add("d", purchase);
		int key = UnityEngine.Random.Range(0, 9);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject.ToString(), GameSettings.instance.Keys[key], true));
		string uriString = string.Format(instance.Links[1], 6, arg, key);
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			if (r.IsSuccessStatusCode)
			{
				string data = r.Data;
				switch (data)
				{
				case "error":
					failed("Unknown error");
					break;
				default:
					data = Utils.XOR(data, GameSettings.instance.Keys[key], false);
					instance.Data.UpdateData(data);
					CheckAndroidEmulator();
					complete(data);
					EventManager.Dispatch("AccountUpdate");
					break;
				}
			}
			else
			{
				failed(r.Exception.Message);
			}
		});
	}

	public static void Rewarded(Action complete, Action<string> failed)
	{
		if (IsOfflineProfile)
		{
			if (failed != null)
			{
				failed(OfflineUnavailableMessage);
			}
			return;
		}
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject = new JsonObject();
		jsonObject.Add("e", AccountID);
		jsonObject.Add("p", AndroidGoogleSignIn.Account.Id);
		jsonObject.Add("s", instance.Data.Session);
		int num = UnityEngine.Random.Range(0, 9);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject.ToString(), GameSettings.instance.Keys[num], true));
		string uriString = string.Format(instance.Links[1], 7, arg, num);
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			if (r.IsSuccessStatusCode)
			{
				switch (r.Data)
				{
				case "error":
					failed("Unknown error");
					break;
				default:
				{
					AccountData data = instance.Data;
					data.Gold = (int)data.Gold + (int)nValue.int1;
					complete();
					EventManager.Dispatch("AccountUpdate");
					break;
				}
				}
			}
			else
			{
				failed(r.Exception.Message);
			}
		});
	}

	public static void UpdateData(Action failed, Action complete)
	{
		if (IsOfflineProfile)
		{
			return;
		}
		JsonObject jsonObject = AccountConvert.CompareDefaultValue(instance.Data);
		JsonObject jsonObject2 = AccountConvert.CompareWeaponValue(instance.Data);
		if (jsonObject.Length == 0 && jsonObject2.Length == 0)
		{
			return;
		}
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject3 = new JsonObject();
		jsonObject3.Add("s", instance.Data.Session);
		jsonObject3.Add("e", AccountID);
		jsonObject3.Add("p", AndroidGoogleSignIn.Account.Id);
		jsonObject3.Add("m", jsonObject);
		jsonObject3.Add("w", jsonObject2);
		int num = UnityEngine.Random.Range(0, 9);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject3.ToString(), GameSettings.instance.Keys[num], true));
		string uriString = string.Format(instance.Links[0], 5, arg, num);
		mPopUp.SetActiveWait(true, Localization.Get("Synchronize data") + "...");
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			mPopUp.SetActiveWait(false);
			if (r.IsSuccessStatusCode)
			{
				switch (r.Data)
				{
				case "error":
					failed();
					UIToast.Show(Localization.Get("Error"));
					break;
				case "session":
					failed();
					UIToast.Show(Localization.Get("Error"));
					break;
				default:
					if (complete != null)
					{
						complete();
					}
					break;
				}
			}
			else
			{
				if (failed != null)
				{
					failed();
				}
				UIToast.Show(Localization.Get("Error"));
			}
		});
	}

	public static void SetSticker(int weapon, int skin, int sticker, int pos, Action complete, Action<string> failed)
	{
		if (IsOfflineProfile)
		{
			if (failed != null)
			{
				failed(OfflineUnavailableMessage);
			}
			return;
		}
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject = new JsonObject();
		jsonObject.Add("e", AccountID);
		jsonObject.Add("p", AndroidGoogleSignIn.Account.Id);
		jsonObject.Add("s", instance.Data.Session);
		jsonObject.Add("w", weapon.ToString("D2"));
		jsonObject.Add("k", skin.ToString("D2"));
		jsonObject.Add("t", sticker.ToString("D2"));
		jsonObject.Add("o", pos.ToString("D2"));
		int num = UnityEngine.Random.Range(0, 9);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject.ToString(), GameSettings.instance.Keys[num], true));
		string uriString = string.Format(instance.Links[1], 2, arg, num);
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			if (r.IsSuccessStatusCode)
			{
				switch (r.Data)
				{
				case "error":
					failed("Unknown error");
					break;
				default:
					DeleteSticker(sticker);
					SetWeaponSticker(weapon, skin, pos, sticker);
					complete();
					EventManager.Dispatch("AccountUpdate");
					break;
				}
			}
			else
			{
				failed(r.Exception.Message);
			}
		});
	}

	public static void DeleteSticker(int weapon, int skin, int pos, Action complete, Action<string> failed)
	{
		if (IsOfflineProfile)
		{
			if (failed != null)
			{
				failed(OfflineUnavailableMessage);
			}
			return;
		}
		HttpClient httpClient = new HttpClient();
		JsonObject jsonObject = new JsonObject();
		jsonObject.Add("e", AccountID);
		jsonObject.Add("p", AndroidGoogleSignIn.Account.Id);
		jsonObject.Add("s", instance.Data.Session);
		jsonObject.Add("w", weapon.ToString("D2"));
		jsonObject.Add("k", skin.ToString("D2"));
		jsonObject.Add("o", pos.ToString("D2"));
		int num = UnityEngine.Random.Range(0, 9);
		string arg = WWW.EscapeURL(Utils.XOR(jsonObject.ToString(), GameSettings.instance.Keys[num], true));
		string uriString = string.Format(instance.Links[1], 3, arg, num);
		httpClient.GetString(new Uri(uriString), (HttpResponseMessage<string> r) =>
		{
			if (r.IsSuccessStatusCode)
			{
				switch (r.Data)
				{
				case "error":
					failed("Unknown error");
					break;
				default:
					DeleteWeaponSticker(weapon, skin, pos);
					complete();
					EventManager.Dispatch("AccountUpdate");
					break;
				}
			}
			else
			{
				failed(r.Exception.Message);
			}
		});
	}

	public static int GetGold()
	{
		return instance.Data.Gold;
	}

	public static int GetXP()
	{
		if (GetLevel() == 250)
		{
			return GetMaxXP();
		}
		return instance.Data.XP;
	}

	public static int GetMaxXP()
	{
		return 150 + 150 * GetLevel();
	}

	public static int GetLevel()
	{
		return instance.Data.Level;
	}

	public static int GetOpenCase()
	{
		return instance.Data.OpenCase;
	}

	public static List<string> GetInAppPurchase()
	{
		List<string> list = new List<string>();
		for (int i = 0; i < instance.Data.InAppPurchase.Count; i++)
		{
			list.Add(instance.Data.InAppPurchase[i]);
		}
		return list;
	}

	public static int GetDeaths()
	{
		return instance.Data.Deaths;
	}

	public static int GetKills()
	{
		return instance.Data.Kills;
	}

	public static int GetHeadshot()
	{
		return instance.Data.Headshot;
	}

	public static void SetWeaponSelected(WeaponType weaponType, int weaponID)
	{
		switch (weaponType)
		{
		case WeaponType.Knife:
			instance.Data.SelectedKnife = weaponID;
			break;
		case WeaponType.Pistol:
			instance.Data.SelectedPistol = weaponID;
			break;
		case WeaponType.Rifle:
			instance.Data.SelectedRifle = weaponID;
			break;
		}
		instance.Data.UpdateSelectedWeapon = true;
	}

	public static int GetWeaponSelected(WeaponType weaponType)
	{
		switch (weaponType)
		{
		case WeaponType.Knife:
			return instance.Data.SelectedKnife;
		case WeaponType.Pistol:
			return instance.Data.SelectedPistol;
		case WeaponType.Rifle:
			return instance.Data.SelectedRifle;
		default:
			return 0;
		}
	}

	public static void SetPlayerSkinSelected(int id, BodyParts part)
	{
		switch (part)
		{
		case BodyParts.Head:
			instance.Data.PlayerSkin.Select[0] = id;
			break;
		case BodyParts.Body:
			instance.Data.PlayerSkin.Select[1] = id;
			break;
		case BodyParts.Legs:
			instance.Data.PlayerSkin.Select[2] = id;
			break;
		}
		instance.Data.UpdateSelectedPlayerSkin = true;
	}

	public static int GetPlayerSkinSelected(BodyParts part)
	{
		switch (part)
		{
		case BodyParts.Head:
			return instance.Data.PlayerSkin.Select[0];
		case BodyParts.Body:
			return instance.Data.PlayerSkin.Select[1];
		case BodyParts.Legs:
			return instance.Data.PlayerSkin.Select[2];
		default:
			return -1;
		}
	}

	public static bool GetPlayerSkin(int id, BodyParts part)
	{
		if (id == 0)
		{
			return true;
		}
		switch (part)
		{
		case BodyParts.Head:
			return instance.Data.PlayerSkin.Head.Contains(id);
		case BodyParts.Body:
			return instance.Data.PlayerSkin.Body.Contains(id);
		case BodyParts.Legs:
			return instance.Data.PlayerSkin.Legs.Contains(id);
		default:
			return false;
		}
	}

	public static bool GetWeapon(int id)
	{
		for (int i = 0; i < GameSettings.instance.Weapons.Count; i++)
		{
			if ((int)GameSettings.instance.Weapons[i].ID != id)
			{
				continue;
			}
			if ((bool)GameSettings.instance.Weapons[i].Secret)
			{
				for (int j = 0; j < instance.Data.Weapons.Count; j++)
				{
					if ((int)instance.Data.Weapons[j].ID == id)
					{
						if (instance.Data.Weapons[j].Skins != null && instance.Data.Weapons[j].Skins.Count != 0)
						{
							return true;
						}
						return false;
					}
				}
				continue;
			}
			return true;
		}
		return false;
	}

	public static void SetWeaponSkin(int id, int skin)
	{
		for (int i = 0; i < instance.Data.Weapons.Count; i++)
		{
			if ((int)instance.Data.Weapons[i].ID == id)
			{
				if (!instance.Data.Weapons[i].Skins.Contains(skin))
				{
					instance.Data.Weapons[i].Skins.Add(skin);
				}
				break;
			}
		}
	}

	public static bool GetWeaponSkin(int id, int skin)
	{
		if (skin == 0)
		{
			return true;
		}
		for (int i = 0; i < instance.Data.Weapons.Count; i++)
		{
			if ((int)instance.Data.Weapons[i].ID == id)
			{
				return instance.Data.Weapons[i].Skins.Contains(skin);
			}
		}
		return false;
	}

	public static void SetWeaponSkinSelected(int id, int skin)
	{
		for (int i = 0; i < instance.Data.Weapons.Count; i++)
		{
			if ((int)instance.Data.Weapons[i].ID == id)
			{
				instance.Data.Weapons[i].LastSkin = instance.Data.Weapons[i].Skin;
				instance.Data.Weapons[i].Skin = skin;
				break;
			}
		}
	}

	public static int GetWeaponSkinSelected(int id)
	{
		if (id == 0)
		{
			return 0;
		}
		for (int i = 0; i < instance.Data.Weapons.Count; i++)
		{
			if ((int)instance.Data.Weapons[i].ID == id)
			{
				return instance.Data.Weapons[i].Skin;
			}
		}
		return 0;
	}

	public static void SetFireStat(int id, int skin)
	{
		if (skin == 0)
		{
			return;
		}
		for (int i = 0; i < instance.Data.Weapons.Count; i++)
		{
			if ((int)instance.Data.Weapons[i].ID != id)
			{
				continue;
			}
			if (instance.Data.Weapons[i].FireStats.Count > skin)
			{
				if ((int)instance.Data.Weapons[i].FireStats[skin] < 0)
				{
					instance.Data.Weapons[i].FireStats[skin] = 0;
				}
				break;
			}
			for (int j = instance.Data.Weapons[i].FireStats.Count - 1; j < skin; j++)
			{
				instance.Data.Weapons[i].FireStats.Add(-1);
			}
			instance.Data.Weapons[i].FireStats[instance.Data.Weapons[i].FireStats.Count - 1] = 0;
			break;
		}
	}

	public static bool GetFireStat(int id, int skin)
	{
		if (skin == 0)
		{
			return false;
		}
		for (int i = 0; i < instance.Data.Weapons.Count; i++)
		{
			if ((int)instance.Data.Weapons[i].ID == id)
			{
				if (instance.Data.Weapons[i].FireStats.Count > skin && (int)instance.Data.Weapons[i].FireStats[skin] != -1)
				{
					return true;
				}
				return false;
			}
		}
		return false;
	}

	public static void SetFireStatCounter(int id, int skin, int value)
	{
		if (skin == 0)
		{
			return;
		}
		for (int i = 0; i < instance.Data.Weapons.Count; i++)
		{
			if ((int)instance.Data.Weapons[i].ID != id)
			{
				continue;
			}
			if (instance.Data.Weapons[i].FireStats.Count > skin)
			{
				instance.Data.Weapons[i].FireStats[skin] = value;
				break;
			}
			for (int j = instance.Data.Weapons[i].FireStats.Count - 1; j < skin; j++)
			{
				instance.Data.Weapons[i].FireStats.Add(-1);
			}
			instance.Data.Weapons[i].FireStats[instance.Data.Weapons[i].FireStats.Count - 1] = value;
			break;
		}
	}

	public static int GetFireStatCounter(int id, int skin)
	{
		if (skin == 0)
		{
			return -1;
		}
		for (int i = 0; i < instance.Data.Weapons.Count; i++)
		{
			if ((int)instance.Data.Weapons[i].ID == id)
			{
				if (instance.Data.Weapons[i].FireStats.Count > skin)
				{
					return instance.Data.Weapons[i].FireStats[skin];
				}
				return -1;
			}
		}
		return -1;
	}

	public static void SetClan(string clan)
	{
		instance.Data.Clan = clan;
		instance.Data.UpdateClan = true;
	}

	public static string GetClan()
	{
		return instance.Data.Clan;
	}

	public static void AddFriends(string friend)
	{
		instance.Data.Friends.Add(friend);
	}

	public static string[] GetFriends()
	{
		return instance.Data.Friends.ToArray();
	}

	public static bool HasFriend(string friend)
	{
		return instance.Data.Friends.Contains(friend);
	}

	public static void DeleteFriend(string friend)
	{
		instance.Data.Friends.Remove(friend);
	}

	public static void SetStickers(int id)
	{
		if (GetStickers(id))
		{
			for (int i = 0; i < instance.Data.Stickers.Count; i++)
			{
				if ((int)instance.Data.Stickers[i].ID == id)
				{
					++instance.Data.Stickers[i].Count;
					break;
				}
			}
		}
		else
		{
			AccountSticker accountSticker = new AccountSticker();
			accountSticker.ID = id;
			accountSticker.Count = 1;
			instance.Data.Stickers.Add(accountSticker);
			instance.Data.SortStickers();
		}
	}

	private static void DeleteSticker(int id)
	{
		if (!GetStickers(id))
		{
			return;
		}
		for (int i = 0; i < instance.Data.Stickers.Count; i++)
		{
			if ((int)instance.Data.Stickers[i].ID == id)
			{
				--instance.Data.Stickers[i].Count;
				if ((int)instance.Data.Stickers[i].Count == 0)
				{
					instance.Data.Stickers.RemoveAt(i);
					instance.Data.SortStickers();
				}
				break;
			}
		}
	}

	public static bool GetStickers(int id)
	{
		for (int i = 0; i < instance.Data.Stickers.Count; i++)
		{
			if ((int)instance.Data.Stickers[i].ID == id)
			{
				return true;
			}
		}
		return false;
	}

	public static int[] GetStickers()
	{
		int[] array = new int[instance.Data.Stickers.Count];
		for (int i = 0; i < instance.Data.Stickers.Count; i++)
		{
			array[i] = instance.Data.Stickers[i].ID;
		}
		return array;
	}

	public static int GetStickerCount(int id)
	{
		for (int i = 0; i < instance.Data.Stickers.Count; i++)
		{
			if ((int)instance.Data.Stickers[i].ID == id)
			{
				return instance.Data.Stickers[i].Count;
			}
		}
		return 0;
	}

	private static void SetWeaponSticker(int weapon, int skin, int pos, int sticker)
	{
		AccountWeaponStickers weaponStickers = GetWeaponStickers(weapon, skin);
		if (HasWeaponSticker(weapon, skin, pos))
		{
			for (int i = 0; i < weaponStickers.StickerData.Count; i++)
			{
				if ((int)weaponStickers.StickerData[i].Index == pos)
				{
					weaponStickers.StickerData[i].StickerID = sticker;
					break;
				}
			}
		}
		else
		{
			AccountWeaponStickerData accountWeaponStickerData = new AccountWeaponStickerData();
			accountWeaponStickerData.Index = pos;
			accountWeaponStickerData.StickerID = sticker;
			weaponStickers.StickerData.Add(accountWeaponStickerData);
			weaponStickers.SortWeaponStickerData();
		}
	}

	public static void DeleteWeaponSticker(int weapon, int skin, int pos)
	{
		AccountWeaponStickers weaponStickers = GetWeaponStickers(weapon, skin);
		if (weaponStickers == null)
		{
			return;
		}
		for (int i = 0; i < weaponStickers.StickerData.Count; i++)
		{
			if ((int)weaponStickers.StickerData[i].Index == pos)
			{
				weaponStickers.StickerData.RemoveAt(i);
				weaponStickers.SortWeaponStickerData();
				break;
			}
		}
	}

	public static bool HasWeaponSticker(int weapon, int skin, int pos)
	{
		for (int i = 0; i < instance.Data.Weapons.Count; i++)
		{
			if ((int)instance.Data.Weapons[i].ID != weapon)
			{
				continue;
			}
			for (int j = 0; j < instance.Data.Weapons[i].Stickers.Count; j++)
			{
				if ((int)instance.Data.Weapons[i].Stickers[j].SkinID != skin)
				{
					continue;
				}
				for (int k = 0; k < instance.Data.Weapons[i].Stickers[j].StickerData.Count; k++)
				{
					if ((int)instance.Data.Weapons[i].Stickers[j].StickerData[k].Index == pos)
					{
						return true;
					}
				}
			}
		}
		return false;
	}

	public static int GetWeaponSticker(int weapon, int skin, int pos)
	{
		for (int i = 0; i < instance.Data.Weapons.Count; i++)
		{
			if ((int)instance.Data.Weapons[i].ID != weapon)
			{
				continue;
			}
			for (int j = 0; j < instance.Data.Weapons[i].Stickers.Count; j++)
			{
				if ((int)instance.Data.Weapons[i].Stickers[j].SkinID != skin)
				{
					continue;
				}
				for (int k = 0; k < instance.Data.Weapons[i].Stickers[j].StickerData.Count; k++)
				{
					if ((int)instance.Data.Weapons[i].Stickers[j].StickerData[k].Index == pos)
					{
						return instance.Data.Weapons[i].Stickers[j].StickerData[k].StickerID;
					}
				}
			}
		}
		return -1;
	}

	public static AccountWeaponStickers GetWeaponStickers(int weapon, int skin)
	{
		for (int i = 0; i < instance.Data.Weapons.Count; i++)
		{
			if ((int)instance.Data.Weapons[i].ID != weapon)
			{
				continue;
			}
			for (int j = 0; j < instance.Data.Weapons[i].Stickers.Count; j++)
			{
				if ((int)instance.Data.Weapons[i].Stickers[j].SkinID == skin)
				{
					return instance.Data.Weapons[i].Stickers[j];
				}
			}
			AccountWeaponStickers accountWeaponStickers = new AccountWeaponStickers();
			accountWeaponStickers.SkinID = skin;
			instance.Data.Weapons[i].Stickers.Add(accountWeaponStickers);
			return instance.Data.Weapons[i].Stickers[instance.Data.Weapons[i].Stickers.Count - 1];
		}
		return new AccountWeaponStickers();
	}
}
