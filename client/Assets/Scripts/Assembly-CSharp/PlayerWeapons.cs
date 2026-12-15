using System;
using System.Collections.Generic;
using DG.Tweening;
using UnityEngine;

public class PlayerWeapons : MonoBehaviour
{
	[Serializable]
	public class PlayerWeaponData
	{
		public bool Enabled;

		public bool CustomData;

		public CryptoInt ID;

		public CryptoBool CanFire;

		public CryptoString Name;

		public CryptoInt FaceDamage;

		public CryptoInt BodyDamage;

		public CryptoInt HandDamage;

		public CryptoInt LegDamage;

		public CryptoFloat FireRate;

		public CryptoFloat Accuracy;

		public CryptoFloat FireAccuracy;

		public CryptoInt FireBullets;

		public CryptoFloat ReloadTime;

		public CryptoFloat Distance;

		public CryptoFloat Mass;

		public CryptoBool Scope;

		public CryptoInt ScopeSize;

		public CryptoFloat ScopeSensitivity;

		public CryptoFloat ScopeRecoil;

		public CryptoFloat ScopeAccuracy;

		public CryptoBool Scope2;

		public CryptoInt Scope2Size;

		public CryptoFloat Scope2Sensitivity;

		public WeaponSound FireSound;

		public WeaponSound ReloadSound;

		public CryptoInt Ammo;

		public CryptoInt AmmoTotal;

		public CryptoInt AmmoMax;

		public CryptoInt Skin;

		public CryptoInt FireStat;

		public CryptoInt[] Stickers;

		public float LastFire;

		public FPWeaponShooter Script;
	}

	public WeaponType SelectedWeapon;

	public bool CanFire = true;

	public bool isDebug;

	[Disabled]
	public bool isFire;

	[Disabled]
	public bool isScope;

	[Disabled]
	public bool isReload;

	private int ReloadTimeID;

	[Disabled]
	public bool Wielded;

	private int WieldedTimeID;

	public bool isDropWeapon;

	public CryptoBool InfiniteAmmo;

	private bool isDryFire;

	private CryptoVector2 FireAccuracy;

	private Ray FireRay;

	private RaycastHit FireRaycastHit;

	private string FireRayTag;

	[Header("Weapons Data")]
	public PlayerWeaponData KnifeData = new PlayerWeaponData();

	public PlayerWeaponData PistolData = new PlayerWeaponData();

	public PlayerWeaponData RifleData = new PlayerWeaponData();

	private bool isUpdateWeaponData;

	[Header("RigidBody")]
	public bool PushRigidbody;

	public float PushRigidbodyForce = 1000f;

	[Header("Sounds")]
	public PlayerSounds Sounds;

	[Header("Others")]
	public LayerMask FireLayers;

	public PlayerInput m_PlayerInput;

	public Camera PlayerCamera;

	public Camera WeaponCamera;

	public nTimer Timer;

	private Dictionary<string, GameObject> WeaponObjects = new Dictionary<string, GameObject>();

	private void Start()
	{
		EventManager.AddListener<DamageInfo>("KillPlayer", KillPlayer);
		Timer.In((int)nValue.int2, true, UpdateValue);
	}

	[ContextMenu("UpdateValue")]
	private void UpdateValue()
	{
		InfiniteAmmo.UpdateValue();
		FireAccuracy.UpdateValue();
		UpdateValueWeaponData(GetSelectedWeaponData());
	}

	private void UpdateValueWeaponData(PlayerWeaponData data)
	{
		data.ID.UpdateValue();
		data.CanFire.UpdateValue();
		data.FaceDamage.UpdateValue();
		data.BodyDamage.UpdateValue();
		data.HandDamage.UpdateValue();
		data.LegDamage.UpdateValue();
		data.FireRate.UpdateValue();
		data.Accuracy.UpdateValue();
		data.FireAccuracy.UpdateValue();
		data.FireBullets.UpdateValue();
		data.ReloadTime.UpdateValue();
		data.Distance.UpdateValue();
		data.Mass.UpdateValue();
		data.Scope.UpdateValue();
		data.ScopeSize.UpdateValue();
		data.ScopeSensitivity.UpdateValue();
		data.ScopeRecoil.UpdateValue();
		data.ScopeAccuracy.UpdateValue();
		data.Scope2.UpdateValue();
		data.Scope2Size.UpdateValue();
		data.Scope2Sensitivity.UpdateValue();
		data.Ammo.UpdateValue();
		data.AmmoTotal.UpdateValue();
		data.AmmoMax.UpdateValue();
		data.Skin.UpdateValue();
		data.FireStat.UpdateValue();
	}

	private void OnEnable()
	{
		UICrosshair.SetActiveCrosshair(true);
		InputManager.GetButtonDownEvent += GetButtonDown;
		InputManager.GetButtonUpEvent += GetButtonUp;
	}

	private void OnDisable()
	{
		UICrosshair.SetActiveCrosshair(false);
		InputManager.GetButtonDownEvent -= GetButtonDown;
		InputManager.GetButtonUpEvent -= GetButtonUp;
		isReload = false;
		isFire = false;
		Timer.Cancel(ReloadTimeID);
		Timer.Cancel(WieldedTimeID);
	}

	private void GetButtonDown(string name)
	{
		switch (name)
		{
		case "Fire":
			isFire = true;
			break;
		case "Aim":
			ScopeWeapon(true);
			break;
		case "Reload":
			ReloadWeapon();
			break;
		case "Pause":
		case "Statistics":
			DeactiveScope();
			break;
		case "SelectWeapon":
			UpdateSelectWeapon();
			break;
		}
	}

	private void GetButtonUp(string name)
	{
		if (name == "Fire")
		{
			isFire = false;
			isDryFire = false;
		}
	}

	private void Update()
	{
		if (isFire)
		{
			FireWeapon();
		}
	}

	private void UpdateSelectWeapon()
	{
		if (SelectedWeapon == WeaponType.Knife)
		{
			if (RifleData.Enabled)
			{
				SetWeapon(WeaponType.Rifle);
			}
			else if (PistolData.Enabled)
			{
				SetWeapon(WeaponType.Pistol);
			}
		}
		else if (SelectedWeapon == WeaponType.Pistol)
		{
			if (KnifeData.Enabled)
			{
				SetWeapon(WeaponType.Knife);
			}
			else if (RifleData.Enabled)
			{
				SetWeapon(WeaponType.Rifle);
			}
		}
		else if (SelectedWeapon == WeaponType.Rifle)
		{
			if (PistolData.Enabled)
			{
				SetWeapon(WeaponType.Pistol);
			}
			else if (KnifeData.Enabled)
			{
				SetWeapon(WeaponType.Knife);
			}
		}
	}

	public PlayerWeaponData GetSelectedWeaponData()
	{
		return GetWeaponData(SelectedWeapon);
	}

	public PlayerWeaponData GetWeaponData(WeaponType weapon)
	{
		switch (weapon)
		{
		case WeaponType.Knife:
			return KnifeData;
		case WeaponType.Pistol:
			return PistolData;
		case WeaponType.Rifle:
			return RifleData;
		default:
			return null;
		}
	}

	public PlayerWeaponData GetWeaponData(int weaponID)
	{
		if ((int)KnifeData.ID == weaponID)
		{
			return KnifeData;
		}
		if ((int)PistolData.ID == weaponID)
		{
			return PistolData;
		}
		if ((int)RifleData.ID == weaponID)
		{
			return RifleData;
		}
		return null;
	}

	public void UpdateWeaponAll()
	{
		UpdateWeaponAll(WeaponManager.DefaultWeaponType);
	}

	public void UpdateWeaponAll(WeaponType selectWeapon)
	{
		UpdateWeaponAll(selectWeapon, null, null, null);
	}

	public void UpdateWeaponAll(WeaponType selectWeapon, WeaponCustomData dataKnife, WeaponCustomData dataPistol, WeaponCustomData dataRifle)
	{
		isUpdateWeaponData = true;
		DeactiveScope();
		DeactiveAll();
		UpdateWeaponData(WeaponType.Knife, dataKnife);
		UpdateWeaponData(WeaponType.Pistol, dataPistol);
		UpdateWeaponData(WeaponType.Rifle, dataRifle);
		Timer.In(nValue.float005, () =>
		{
			SetWeapon(selectWeapon, false);
			isUpdateWeaponData = false;
		});
		UpdateShowButtons();
	}

	public void UpdateWeapon(WeaponType type, bool isSelectWeapon)
	{
		UpdateWeapon(type, isSelectWeapon, null);
	}

	public void UpdateWeapon(WeaponType type, bool isSelectWeapon, WeaponCustomData customData)
	{
		int weaponID = WeaponManager.GetSelectWeapon(type);
		Timer.In(nValue.float005, () =>
		{
			isUpdateWeaponData = true;
			DeactiveAll();
			WeaponManager.SetSelectWeapon(type, weaponID);
			UpdateWeaponData(type, customData);
			Timer.In(nValue.float005, () =>
			{
				if (isSelectWeapon)
				{
					SetWeapon(type, false);
				}
				else
				{
					SetWeapon(SelectedWeapon, false);
				}
				isUpdateWeaponData = false;
			});
			UpdateShowButtons();
		});
	}

	private void UpdateShowButtons()
	{
		byte b = (byte)(int)nValue.int0;
		if (KnifeData.Enabled)
		{
			b++;
		}
		if (PistolData.Enabled)
		{
			b++;
		}
		if (RifleData.Enabled)
		{
			b++;
		}
		if (b >= (int)nValue.int2)
		{
			UIControllerList.SelectWeapon.cachedGameObject.SetActive(true);
		}
		else
		{
			UIControllerList.SelectWeapon.cachedGameObject.SetActive(false);
		}
	}

	private void UpdateWeaponData(WeaponType weaponType)
	{
		UpdateWeaponData(weaponType, null);
	}

	private void UpdateWeaponData(WeaponType weaponType, WeaponCustomData customData)
	{
		WeaponData data = null;
		switch (weaponType)
		{
		case WeaponType.Knife:
			if (WeaponManager.HasSelectWeapon(WeaponType.Knife))
			{
				data = WeaponManager.GetSelectWeaponData(WeaponType.Knife);
			}
			break;
		case WeaponType.Pistol:
			if (WeaponManager.HasSelectWeapon(WeaponType.Pistol))
			{
				data = WeaponManager.GetSelectWeaponData(WeaponType.Pistol);
			}
			break;
		case WeaponType.Rifle:
			if (WeaponManager.HasSelectWeapon(WeaponType.Rifle))
			{
				data = WeaponManager.GetSelectWeaponData(WeaponType.Rifle);
			}
			break;
		}
		UpdateWeaponData(weaponType, data, true, customData);
	}

	private void UpdateWeaponData(WeaponType weaponType, WeaponData data, bool isUpgrade, WeaponCustomData customData)
	{
		PlayerWeaponData playerWeaponData = new PlayerWeaponData();
		if (data != null && !WeaponObjects.ContainsKey(data.Name) && data.FpsPrefab != null)
		{
			GameObject fpsPrefab = data.FpsPrefab;
			fpsPrefab = Utils.AddChild(fpsPrefab, m_PlayerInput.FPCamera.transform);
			WeaponObjects.Add(data.Name, fpsPrefab);
			fpsPrefab.SetActive(true);
		}
		if (data != null)
		{
			playerWeaponData.Enabled = true;
			playerWeaponData.CustomData = false;
			playerWeaponData.ID = (int)data.ID;
			playerWeaponData.CanFire = (bool)data.CanFire;
			playerWeaponData.Name = (string)data.Name;
			playerWeaponData.FaceDamage = (int)data.FaceDamage;
			playerWeaponData.BodyDamage = (int)data.BodyDamage;
			playerWeaponData.HandDamage = (int)data.HandDamage;
			playerWeaponData.LegDamage = (int)data.LegDamage;
			playerWeaponData.FireRate = (float)data.FireRate;
			playerWeaponData.Accuracy = (float)data.Accuracy;
			playerWeaponData.FireAccuracy = (float)data.FireAccuracy;
			playerWeaponData.Ammo = (int)data.Ammo;
			playerWeaponData.AmmoTotal = (int)data.Ammo;
			playerWeaponData.AmmoMax = (int)data.MaxAmmo;
			playerWeaponData.Mass = (float)data.Mass;
			playerWeaponData.FireBullets = (int)data.FireBullets;
			playerWeaponData.ReloadTime = (float)data.ReloadTime;
			playerWeaponData.Distance = (float)data.Distance;
			playerWeaponData.Scope = (bool)data.Scope;
			playerWeaponData.ScopeSize = (int)data.ScopeSize;
			playerWeaponData.ScopeSensitivity = (float)data.ScopeSensitivity;
			playerWeaponData.ScopeRecoil = (float)data.ScopeRecoil;
			playerWeaponData.ScopeAccuracy = (float)data.ScopeAccuracy;
			playerWeaponData.Scope2 = (bool)data.Scope2;
			playerWeaponData.Scope2Size = (int)data.Scope2Size;
			playerWeaponData.Scope2Sensitivity = (float)data.Scope2Sensitivity;
			playerWeaponData.FireSound = data.FireSound;
			playerWeaponData.ReloadSound = data.ReloadSound;
			playerWeaponData.Skin = AccountManager.GetWeaponSkinSelected(playerWeaponData.ID);
			playerWeaponData.FireStat = AccountManager.GetFireStatCounter(playerWeaponData.ID, playerWeaponData.Skin);
			playerWeaponData.Stickers = Utils.ArrayIntToArrayCryptoInt(AccountManager.GetWeaponStickers(playerWeaponData.ID, playerWeaponData.Skin).ToArray());
			playerWeaponData.LastFire = 0f;
			playerWeaponData.Script = WeaponObjects[data.Name].GetComponent<FPWeaponShooter>();
			if (customData != null)
			{
				playerWeaponData.CustomData = true;
				if ((int)customData.FaceDamage != -(int)nValue.int1)
				{
					playerWeaponData.FaceDamage = (int)customData.FaceDamage;
				}
				if ((int)customData.BodyDamage != -(int)nValue.int1)
				{
					playerWeaponData.BodyDamage = (int)customData.BodyDamage;
				}
				if ((int)customData.HandDamage != -(int)nValue.int1)
				{
					playerWeaponData.HandDamage = (int)customData.HandDamage;
				}
				if ((int)customData.LegDamage != -(int)nValue.int1)
				{
					playerWeaponData.LegDamage = (int)customData.LegDamage;
				}
				if ((int)customData.Ammo != -(int)nValue.int1)
				{
					playerWeaponData.Ammo = (int)customData.Ammo;
				}
				if ((int)customData.AmmoMax != -(int)nValue.int1)
				{
					playerWeaponData.AmmoMax = (int)customData.AmmoMax;
				}
				if ((int)customData.AmmoTotal != -(int)nValue.int1)
				{
					playerWeaponData.AmmoTotal = (int)customData.AmmoTotal;
				}
				if ((int)customData.Skin != -(int)nValue.int1)
				{
					playerWeaponData.Skin = (int)customData.Skin;
				}
				if ((bool)customData.FireStat)
				{
					playerWeaponData.FireStat = (int)customData.FireStatCounter;
				}
				else
				{
					playerWeaponData.FireStat = -1;
				}
				if (customData.Stickers != null && customData.Stickers.Length > 0)
				{
					playerWeaponData.Stickers = customData.Stickers;
				}
			}
			playerWeaponData.Script.UpdateWeaponData(playerWeaponData);
		}
		else
		{
			playerWeaponData.Enabled = false;
		}
		switch (weaponType)
		{
		case WeaponType.Knife:
			KnifeData = playerWeaponData;
			break;
		case WeaponType.Pistol:
			PistolData = playerWeaponData;
			break;
		case WeaponType.Rifle:
			RifleData = playerWeaponData;
			break;
		}
	}

	public void SetWeapon(WeaponType weapon)
	{
		SetWeapon(weapon, true);
	}

	public void SetWeapon(WeaponType weapon, bool checkSelectedWeapon)
	{
		if ((!checkSelectedWeapon || SelectedWeapon != weapon) && GetWeaponData(weapon).Enabled)
		{
			DeactiveScope();
			DeactiveAll();
			SelectedWeapon = weapon;
			PlayerWeaponData selectedWeaponData = GetSelectedWeaponData();
			UICrosshair.SetAccuracy(selectedWeaponData.Accuracy);
			UIGameManager.SetAmmoLabel(selectedWeaponData.Ammo, selectedWeaponData.AmmoMax, InfiniteAmmo);
			UIControllerList.Aim.cachedGameObject.SetActive((bool)selectedWeaponData.Scope || (bool)selectedWeaponData.Scope2);
			m_PlayerInput.SetPlayerSpeed(selectedWeaponData.Mass);
			Timer.Cancel(ReloadTimeID);
			isReload = false;
			Sounds.Stop();
			Timer.Cancel(WieldedTimeID);
			Wielded = true;
			WieldedTimeID = Timer.In(nValue.float05, () =>
			{
				Wielded = false;
			});
			switch (weapon)
			{
			case WeaponType.Knife:
				KnifeData.Script.Active();
				m_PlayerInput.Controller.SetWeapon(KnifeData);
				break;
			case WeaponType.Pistol:
				PistolData.Script.Active();
				m_PlayerInput.Controller.SetWeapon(PistolData);
				break;
			case WeaponType.Rifle:
				RifleData.Script.Active();
				m_PlayerInput.Controller.SetWeapon(RifleData);
				break;
			}
		}
	}

	private void DeactiveAll()
	{
		if (KnifeData.Script != null)
		{
			KnifeData.Script.Deactive();
		}
		if (PistolData.Script != null)
		{
			PistolData.Script.Deactive();
		}
		if (RifleData.Script != null)
		{
			RifleData.Script.Deactive();
		}
	}

	public void FireWeapon()
	{
		if (CanFire && !isReload && GameManager.GetRoundState() != RoundState.EndRound)
		{
			switch (SelectedWeapon)
			{
			case WeaponType.Knife:
				Fire(KnifeData);
				break;
			case WeaponType.Pistol:
				Fire(PistolData);
				break;
			case WeaponType.Rifle:
				Fire(RifleData);
				break;
			}
		}
	}

	private void Fire(PlayerWeaponData weapon)
	{
		if (Wielded || weapon.LastFire > Time.time || isUpdateWeaponData || !weapon.CanFire)
		{
			return;
		}
		if ((bool)weapon.Script.Knife.Enabled)
		{
			weapon.LastFire = Time.time + (float)weapon.FireRate;
			Sounds.Play(weapon.FireSound);
			weapon.Script.Fire();
			Timer.In(weapon.Script.Knife.Delay, () =>
			{
				FireData(weapon);
			});
		}
		else if ((int)weapon.Ammo > 0)
		{
			--weapon.Ammo;
			weapon.LastFire = Time.time + (float)weapon.FireRate;
			Sounds.Play(weapon.FireSound);
			weapon.Script.Fire();
			FireData(weapon);
			if (isScope && (bool)weapon.Scope && (float)weapon.ScopeRecoil != (float)(int)nValue.int0)
			{
				m_PlayerInput.FPCamera.Pitch -= weapon.ScopeRecoil;
				float num = (float)weapon.ScopeRecoil / (float)(int)nValue.int2;
				m_PlayerInput.FPCamera.Yaw += UnityEngine.Random.Range(0f - num, num);
			}
		}
		else if ((int)weapon.AmmoMax == 0)
		{
			DryFire(weapon);
		}
		else
		{
			Reload(weapon);
		}
	}

	private void FireData(PlayerWeaponData weapon)
	{
		// A live server room owns damage and health; a tutorial/range/local
		// match (or a dropped connection) is a local game, as in 5.0.5.
		bool authoritative = NetClient.Instance != null && NetClient.Instance.IsAuthoritative;
		UIGameManager.SetAmmoLabel(weapon.Ammo, weapon.AmmoMax, InfiniteAmmo);
		DecalInfo decalInfo = DecalInfo.Get();
		if (SelectedWeapon == WeaponType.Knife)
		{
			decalInfo.isKnife = true;
		}
		for (int i = nValue.int0; i < (int)weapon.FireBullets; i++)
		{
			if (isScope && (bool)weapon.Scope)
			{
				FireAccuracy = UICrosshair.Fire(weapon.ScopeAccuracy);
			}
			else
			{
				FireAccuracy = UICrosshair.Fire(weapon.FireAccuracy);
			}
			FireAccuracy.x = UnityEngine.Random.Range(0f - FireAccuracy.x, FireAccuracy.x);
			FireAccuracy.y = UnityEngine.Random.Range(0f - FireAccuracy.y, FireAccuracy.y);
			FireRay = PlayerCamera.ViewportPointToRay(new Vector3((float)nValue.float05 + FireAccuracy.x, (float)nValue.float05 + FireAccuracy.y, (int)nValue.int0));
			bool rayPlayers = nRaycast.RaycastFire(FireRay, weapon.Distance, "PlayerMain", "PlayerMain2", "Player", FireLayers);
			if (rayPlayers)
			{
				bool playerGate = CheckPlayerRaycast(nRaycast.hitPoint, weapon.Distance);
				LogShot(weapon, authoritative, true, playerGate, nRaycast.hitTransform, "Player", nRaycast.hitPoint);
				if (playerGate)
				{
					if (decalInfo.BloodDecal == (int)nValue.int200)
					{
						decalInfo.BloodDecal = (byte)decalInfo.Points.Count;
						decalInfo.Points.Add(nRaycast.hitPoint);
						decalInfo.Normals.Add(Vector3.zero);
					}
					if (!authoritative)
					{
						DamageInfo value = DamageInfo.Get(weapon.BodyDamage, m_PlayerInput.PlayerTransform.position, m_PlayerInput.PlayerTeam, weapon.ID, weapon.Skin, PhotonNetwork.player.ID, false);
						LogLocalDamage(weapon, nRaycast.hitTransform);
						nRaycast.hitTransform.SendMessage("Damage", value, SendMessageOptions.DontRequireReceiver);
					}
					if (!isScope)
					{
						SparkEffectManager.Fire(nRaycast.hitPoint, nRaycast.hitDistance);
					}
				}
			}
			else
			{
				bool geometry = Physics.Raycast(FireRay, out FireRaycastHit, weapon.Distance, FireLayers);
				bool geometryGate = geometry && CheckPlayerRaycast(FireRaycastHit.point, weapon.Distance);
				LogShot(weapon, authoritative, false, geometryGate, geometry ? FireRaycastHit.transform : null, geometry ? FireRaycastHit.transform.tag : "none", geometry ? FireRaycastHit.point : Vector3.zero);
				if (!geometryGate)
				{
					continue;
				}
				FireRayTag = FireRaycastHit.transform.tag;
				if (!(FireRayTag != "IgnoreDecal") || !(FireRayTag != "PlayerSkin"))
				{
					continue;
				}
				if (FireRayTag == "RigidbodyObject")
				{
					if (PushRigidbody)
					{
						FireRaycastHit.transform.GetComponent<RigidbodyObject>().Force(PlayerCamera.transform.forward * PushRigidbodyForce);
					}
					continue;
				}
				if (FireRayTag == "DamageObject")
				{
					if (!authoritative)
					{
						DamageInfo value2 = DamageInfo.Get(weapon.BodyDamage, m_PlayerInput.PlayerTransform.position, m_PlayerInput.PlayerTeam, weapon.ID, weapon.Skin, PhotonNetwork.player.ID, false);
						LogLocalDamage(weapon, FireRaycastHit.transform);
						FireRaycastHit.transform.SendMessage("Damage", value2, SendMessageOptions.DontRequireReceiver);
					}
					continue;
				}
				if (FireRayTag == "PaintObject")
				{
					EventManager.Dispatch("Paint", FireRaycastHit);
					FireRaycastHit.transform.SendMessage("OnPaint", FireRaycastHit, SendMessageOptions.DontRequireReceiver);
					continue;
				}
				if (FireRayTag == "CreativeObject")
				{
					EventManager.Dispatch("Creative", FireRaycastHit);
					continue;
				}
				decalInfo.Points.Add(FireRaycastHit.point);
				decalInfo.Normals.Add(FireRaycastHit.normal);
				if (!isScope)
				{
					SparkEffectManager.Fire(FireRaycastHit.point, FireRaycastHit.distance);
				}
			}
		}
		m_PlayerInput.Controller.FireWeapon(decalInfo);
	}

	private static int shotLogIndex;

	/// <summary>
	/// Written right before the local SendMessage("Damage"):
	/// - offline the line means the hit really was delivered to the target;
	/// - with a live server room the line must not appear at all, because the
	///   server owns weapons, damage and health.
	/// </summary>
	private void LogLocalDamage(PlayerWeaponData weapon, Transform target)
	{
		VlalLog.Info("[Shot] local damage #" + shotLogIndex + " weapon=" + weapon.ID + " target=" + (target == null ? "null" : target.name) + " dmg=" + weapon.BodyDamage);
	}

	/// <summary>
	/// One line per pellet of the real shot chain: which weapon, whether the
	/// camera gate let the hit through, what was hit, and whether a live server
	/// owns the damage. When the gate fails the reason is spelled out, because
	/// "no damage offline" has three very different causes (no camera box, a
	/// camera box the back ray misses, or the player's own collider in the way).
	/// </summary>
	private void LogShot(PlayerWeaponData weapon, bool authoritative, bool rayPlayers, bool gate, Transform target, string tag, Vector3 point)
	{
		shotLogIndex++;
		int boxes = nRaycast.boxList.Count;
		int cameraBoxes = 0;
		for (int i = 0; i < boxes; i++)
		{
			nCollider box = nRaycast.boxList[i];
			if (box != null && box.layer == "PlayerCamera")
			{
				cameraBoxes++;
			}
		}
		string line = "[Shot] fireData #" + shotLogIndex + " weapon=" + weapon.ID + " scope=" + isScope + " gate=" + gate + " rayPlayers=" + rayPlayers + " target=" + (target == null ? "null" : target.name) + " tag=" + tag + " authoritative=" + authoritative + " boxes=" + boxes + " camBox=" + (cameraBoxes > 0);
		// The gate only exists for a real hit: with no hit there is no point to
		// send a back ray from, so "no camera box" would be a lie.
		if (!gate && target != null)
		{
			line = line + " diag=" + GateDiagnostics(point, (float)weapon.Distance);
		}
		VlalLog.Info(line);
	}

	/// <summary>Why <see cref="CheckPlayerRaycast" /> said no. Mirrors
	/// nRaycast.RaycastCheck step by step, without touching its statics.</summary>
	private string GateDiagnostics(Vector3 point, float distance)
	{
		if (nRaycast.boxList.Count == 0)
		{
			return "no-boxes";
		}
		Ray back = new Ray(point, -FireRay.direction);
		int cameraBoxes = 0;
		int cameraHits = 0;
		float nearest = float.MaxValue;
		Transform nearestTransform = null;
		for (int i = 0; i < nRaycast.boxList.Count; i++)
		{
			nCollider box = nRaycast.boxList[i];
			if (box == null || box.layer != "PlayerCamera")
			{
				continue;
			}
			cameraBoxes++;
			if (box.Raycast(back, distance, true))
			{
				cameraHits++;
				if (box.distance < nearest)
				{
					nearest = box.distance;
					nearestTransform = box.cachedTransform;
				}
			}
		}
		if (cameraBoxes == 0)
		{
			return "no-camera-box";
		}
		if (cameraHits == 0)
		{
			return "camera-box-not-hit";
		}
		RaycastHit blocker;
		if (Physics.Raycast(back, out blocker, distance, FireLayers) && blocker.distance < nearest)
		{
			return "blocked distance=" + blocker.distance.ToString("F3") + " by=" + blocker.transform.name + " camera=" + nearest.ToString("F3");
		}
		if (m_PlayerInput.FPCamera.Transform != nearestTransform)
		{
			return "camera-mismatch box=" + nearestTransform.name + " cam=" + m_PlayerInput.FPCamera.Transform.name;
		}
		return "unknown";
	}

	private bool CheckPlayerRaycast(Vector3 point, float distance)
	{
		if (nRaycast.RaycastCheck(new Ray(point, -FireRay.direction), m_PlayerInput.FPCamera.Transform, distance, "PlayerCamera", FireLayers))
		{
			return true;
		}
		Debug.DrawRay(point, -FireRay.direction, Color.red, 5f);
		return false;
	}

	private void DryFire(PlayerWeaponData weapon)
	{
		if (!isDryFire)
		{
			isDryFire = true;
			weapon.Script.DryFire();
			Sounds.Play(WeaponSound.AmmoEmpty);
		}
	}

	private void ReloadWeapon()
	{
		if (isReload)
		{
			return;
		}
		switch (SelectedWeapon)
		{
		case WeaponType.Knife:
			if (KnifeData.Script != null)
			{
				KnifeData.Script.StartInspectWeapon();
			}
			break;
		case WeaponType.Pistol:
			Reload(PistolData);
			break;
		case WeaponType.Rifle:
			Reload(RifleData);
			break;
		}
	}

	private void Reload(PlayerWeaponData weapon)
	{
		if (!weapon.Enabled || Wielded)
		{
			return;
		}
		if (isScope)
		{
			DeactiveScope();
		}
		if ((int)weapon.Ammo == (int)weapon.AmmoTotal || (int)weapon.AmmoMax == (int)nValue.int0)
		{
			weapon.Script.StartInspectWeapon();
			return;
		}
		isReload = true;
		Sounds.Play(weapon.ReloadSound);
		weapon.Script.Reload(weapon.ReloadTime);
		m_PlayerInput.Controller.ReloadWeapon();
		ReloadTimeID = Timer.In((float)weapon.ReloadTime + (float)nValue.float05, () =>
		{
			isReload = false;
			if ((bool)InfiniteAmmo)
			{
				weapon.Ammo = weapon.AmmoTotal;
			}
			else if ((int)weapon.AmmoMax > (int)weapon.AmmoTotal)
			{
				PlayerWeaponData playerWeaponData = weapon;
				playerWeaponData.AmmoMax = (int)playerWeaponData.AmmoMax - ((int)weapon.AmmoTotal - (int)weapon.Ammo);
				weapon.Ammo = weapon.AmmoTotal;
			}
			else
			{
				int num = weapon.Ammo;
				PlayerWeaponData playerWeaponData2 = weapon;
				playerWeaponData2.Ammo = (int)playerWeaponData2.Ammo + (int)weapon.AmmoMax;
				weapon.Ammo = Mathf.Min(weapon.AmmoTotal, weapon.Ammo);
				PlayerWeaponData playerWeaponData3 = weapon;
				playerWeaponData3.AmmoMax = (int)playerWeaponData3.AmmoMax - ((int)weapon.Ammo - num);
				weapon.AmmoMax = Mathf.Max(nValue.int0, weapon.AmmoMax);
			}
			UIGameManager.SetAmmoLabel(weapon.Ammo, weapon.AmmoMax, InfiniteAmmo);
		});
	}

	private void ScopeWeapon(bool check)
	{
		if ((check && isReload) || (!GetSelectedWeaponData().Scope && !GetSelectedWeaponData().Scope2 && check))
		{
			return;
		}
		isScope = !isScope;
		LODObject.isScope = isScope;
		DOTween.Kill("Scope");
		DOTween.Kill("Scope2");
		if (isScope)
		{
			if ((bool)GetSelectedWeaponData().Scope)
			{
				PlayerCamera.DOFieldOfView((int)GetSelectedWeaponData().ScopeSize, nValue.float02).id = "Scope";
				WeaponCamera.fieldOfView = (int)nValue.int1;
				UICrosshair.SetActiveScope(true);
			}
			else if ((bool)GetSelectedWeaponData().Scope2)
			{
				PlayerCamera.DOFieldOfView((int)GetSelectedWeaponData().Scope2Size, nValue.float02).id = "Scope";
				WeaponCamera.DOFieldOfView((int)GetSelectedWeaponData().Scope2Size, nValue.float02).id = "Scope2";
			}
		}
		else
		{
			DOTween.Kill("Scope");
			DOTween.Kill("Scope2");
			PlayerCamera.DOFieldOfView(nValue.float60, nValue.float02).id = "Scope";
			if ((bool)GetSelectedWeaponData().Scope2)
			{
				WeaponCamera.DOFieldOfView(nValue.float60, nValue.float02).id = "Scope2";
			}
			else
			{
				WeaponCamera.fieldOfView = nValue.float60;
			}
			UICrosshair.SetActiveScope(false);
		}
		GetSelectedWeaponData().Script.ScopeRifle();
	}

	public void DeactiveScope()
	{
		if (isScope)
		{
			ScopeWeapon(false);
		}
		if ((bool)m_PlayerInput.Dead)
		{
			UICrosshair.SetActiveCrosshair(false);
		}
	}

	private void KillPlayer(DamageInfo damageInfo)
	{
		PlayerWeaponData playerWeaponData = null;
		if (PistolData.Enabled && (int)PistolData.ID == damageInfo.WeaponID && PistolData.Script.FireStat.Enabled)
		{
			playerWeaponData = PistolData;
		}
		else if (RifleData.Enabled && (int)RifleData.ID == damageInfo.WeaponID && RifleData.Script.FireStat.Enabled)
		{
			playerWeaponData = RifleData;
		}
		if (playerWeaponData != null && !playerWeaponData.CustomData)
		{
			int num = AccountManager.GetFireStatCounter(damageInfo.WeaponID, damageInfo.WeaponSkinID) + (int)nValue.int1;
			playerWeaponData.Script.UpdateFireStat(num);
			PlayerRoundManager.SetFireStat1(damageInfo.WeaponID, damageInfo.WeaponSkinID);
			AccountManager.SetFireStatCounter(damageInfo.WeaponID, damageInfo.WeaponSkinID, num);
			m_PlayerInput.Controller.UpdateFireStatValue(playerWeaponData.ID);
		}
	}

	public void DropWeapon()
	{
		DropWeapon(SelectedWeapon);
	}

	public void DropWeapon(WeaponType type)
	{
		if (type != WeaponType.Knife)
		{
			PlayerWeaponData weaponData = GetWeaponData(type);
			if (weaponData.Enabled)
			{
				DropWeaponManager.CreateWeapon(false, (byte)(int)weaponData.ID, (byte)(int)weaponData.Skin, true, m_PlayerInput.PlayerTransform.position, m_PlayerInput.PlayerTransform.eulerAngles, StickersToByteArray(weaponData.Stickers), weaponData.FireStat, weaponData.Ammo, weaponData.AmmoMax);
			}
		}
	}

	private byte[] StickersToByteArray(CryptoInt[] stickers)
	{
		byte[] array = new byte[stickers.Length];
		for (int i = 0; i < array.Length; i++)
		{
			array[i] = (byte)(int)stickers[i];
		}
		return array;
	}
}
