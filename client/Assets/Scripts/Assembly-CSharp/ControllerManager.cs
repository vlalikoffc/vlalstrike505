using System.Collections.Generic;
using Photon;
using UnityEngine;

public class ControllerManager : PunBehaviour, IPunObservable
{
	private Transform PlayerTransform;

	[HideInInspector]
	public PlayerInput PlayerInput;

	[HideInInspector]
	public PlayerSkin PlayerSkin;

	private Vector3 PlayerPositionWidth = new Vector3((int)nValue.int0, 0f - (float)nValue.float008, (int)nValue.int0);

	private int falsePositives;

	private byte pGroup;

	public static List<ControllerManager> ControllerList = new List<ControllerManager>();

	private void Awake()
	{
		PhotonClassesManager.Add(this);
		// Ported guard of 3.7.0 (ControllerManager.Awake there): a clone owns no
		// view id until PhotonNetwork.Instantiate has written it, and a roster that
		// has not arrived has no row for that id, so owner is legitimately null at
		// this point. Without the guard the tutorial and the range died here with a
		// NullReferenceException and the player never got its controls.
		PhotonView selfView = base.photonView;
		PhotonPlayer viewOwner = (selfView != null) ? selfView.owner : null;
		bool isLocalView = (selfView == null) || selfView.isMine;
		if (viewOwner != null)
		{
			base.name = viewOwner.NickName;
		}
		VlalLog.Info("[Controller] awake view=" + ((selfView == null) ? 0 : selfView.viewID) +
			" owner=" + ((selfView == null) ? -1 : selfView.ownerId) +
			" mine=" + isLocalView +
			" ownerName=" + ((viewOwner == null) ? "<none>" : viewOwner.NickName) +
			" local=" + ((PhotonNetwork.player == null) ? -1 : PhotonNetwork.player.ID));
		if (!isLocalView)
		{
			ControllerList.Add(this);
		}
		ControllerList.RemoveAll((ControllerManager item) => item == null);
		if (isLocalView)
		{
			PlayerTransform = Utils.AddChild(GameSettings.instance.PlayerController, base.transform).transform;
			PlayerInput = PlayerTransform.GetComponent<PlayerInput>();
			return;
		}
		int ownerId = (selfView == null) ? 0 : selfView.ownerId;
		PlayerTransform = Utils.AddChild(GameSettings.instance.PlayerSkin, base.transform).transform;
		PlayerSkin = PlayerTransform.GetComponent<PlayerSkin>();
		PlayerSkin.PlayerRagdoll = Utils.AddChild(GameSettings.instance.PlayerRagdoll, base.transform, new Vector3((int)nValue.int0, 2000f, ownerId)).GetComponent<RagdollObject>();
		PlayerSkin.PlayerRagdoll.defaultPosition = new Vector3((int)nValue.int0, 2000f, ownerId);
	}

	public override void OnPhotonPlayerConnected(PhotonPlayer playerConnect)
	{
		if (base.photonView.isMine)
		{
			bool activeSelf = PlayerInput.gameObject.activeSelf;
			Team playerTeam = PlayerInput.PlayerTeam;
			int num = AccountManager.GetPlayerSkinSelected(BodyParts.Head);
			int num2 = AccountManager.GetPlayerSkinSelected(BodyParts.Body);
			int num3 = AccountManager.GetPlayerSkinSelected(BodyParts.Legs);
			if (playerTeam == Team.Red && (bool)PlayerInput.Zombie)
			{
				num = 99;
				num2 = 99;
				num3 = 99;
			}
			PlayerWeapons.PlayerWeaponData selectedWeaponData = PlayerInput.PlayerWeapon.GetSelectedWeaponData();
			int num4 = selectedWeaponData.ID;
			int num5 = selectedWeaponData.Skin;
			int num6 = selectedWeaponData.FireStat;
			byte[] array = Utils.SerializeWeaponStickers(num4, num5);
			pGroup = base.photonView.group;
			base.photonView.group = 0;
			base.photonView.RPC("PhotonConnected", playerConnect, activeSelf, (byte)num, (byte)num2, (byte)num3, (byte)playerTeam, (byte)num4, (byte)num5, num6, array);
			base.photonView.group = pGroup;
		}
	}

	[PunRPC]
	private void PhotonConnected(bool activePlayer, byte head, byte body, byte legs, byte team, byte weaponID, byte weaponSkin, int fireStat, byte[] stickers)
	{
		PlayerSkin.PlayerTeam = (Team)team;
		PlayerSkin.SetSkin(head, body, legs);
		PlayerSkin.SetSkin(head, head, head);
		if (activePlayer)
		{
			PhotonActivePlayer(Vector3.zero, Vector3.zero);
			PlayerSkin.SetWeapon(WeaponManager.GetWeaponData(weaponID), weaponSkin, fireStat, stickers);
		}
	}

	public void OnPhotonSerializeView(PhotonStream stream, PhotonMessageInfo info)
	{
		if (stream.isWriting)
		{
			stream.SendNext(PlayerTransform.position + PlayerPositionWidth);
			stream.SendNext(PlayerTransform.rotation);
			stream.SendNext((!(PlayerInput.MoveAxis.y < 0f)) ? PlayerInput.MoveAxis.magnitude : (0f - PlayerInput.MoveAxis.magnitude));
			stream.SendNext(PlayerInput.mCharacterController.isGrounded);
			stream.SendNext(PlayerInput.RotateCamera);
		}
		else
		{
			PlayerSkin.PhotonPosition = (Vector3)stream.ReceiveNext();
			PlayerSkin.PhotonRotation = (Quaternion)stream.ReceiveNext();
			PlayerSkin.SetMove((float)stream.ReceiveNext());
			PlayerSkin.SetGrounded((bool)stream.ReceiveNext());
			PlayerSkin.SetRotate((float)stream.ReceiveNext());
		}
	}

	public void SetWeapon(PlayerWeapons.PlayerWeaponData weaponData)
	{
		int num = weaponData.ID;
		int num2 = weaponData.Skin;
		int num3 = weaponData.FireStat;
		byte[] array = Utils.SerializeWeaponStickers(num, num2);
		pGroup = base.photonView.group;
		base.photonView.group = 0;
		base.photonView.RPC("PhotonSetWeapon", PhotonTargets.Others, (byte)num, (byte)num2, num3, array);
		base.photonView.group = pGroup;
	}

	[PunRPC]
	private void PhotonSetWeapon(byte weaponID, byte skinID, int firestat, byte[] stickers)
	{
		PlayerSkin.SetWeapon(WeaponManager.GetWeaponData(weaponID), skinID, firestat, stickers);
	}

	public void FireWeapon(DecalInfo decalInfo)
	{
		base.photonView.RPC("PhotonFireWeapon", PhotonTargets.All, decalInfo);
	}

	[PunRPC]
	private void PhotonFireWeapon(DecalInfo decalInfo)
	{
		if (!base.photonView.isMine)
		{
			PlayerSkin.Fire();
		}
		DecalsManager.FireWeapon(decalInfo);
	}

	public void ReloadWeapon()
	{
		base.photonView.RPC("PhotonReloadWeapon", PhotonTargets.Others);
	}

	[PunRPC]
	public void PhotonReloadWeapon()
	{
		PlayerSkin.Reload();
	}

	public void ActivePlayer(Vector3 pos, Vector3 rot)
	{
		if (base.photonView.isMine)
		{
			PlayerInput.FPController.Activate();
			PlayerInput.FPController.Stop();
			PlayerInput.FPController.SetPosition(pos);
			PlayerInput.FPCamera.SetRotation(rot);
			PhotonNetwork.player.SetDead(false);
		}
		pGroup = base.photonView.group;
		base.photonView.group = 0;
		base.photonView.RPC("PhotonActivePlayer", PhotonTargets.Others, pos, rot);
		base.photonView.group = pGroup;
	}

	[PunRPC]
	private void PhotonActivePlayer(Vector3 pos, Vector3 rot)
	{
		if (!base.photonView.isMine)
		{
			PlayerSkin.PlayerRagdoll.Deactive();
			PlayerSkin.SetPosition(pos);
			PlayerSkin.SetRotation(rot);
			PlayerSkin.Dead = false;
			PlayerSkin.PlayerRoot.SetActive(true);
			PlayerSkin.StartDamageTime();
			PlayerSkin.UpdateSkin();
		}
	}

	public void DeactivePlayer()
	{
		DeactivePlayer(Vector3.zero, false);
	}

	public void DeactivePlayer(Vector3 force)
	{
		DeactivePlayer(force, false);
	}

	public void DeactivePlayer(Vector3 force, bool headshot)
	{
		if (base.photonView.isMine)
		{
			PlayerInput.FPController.Deactivate();
			PhotonNetwork.player.SetDead(true);
		}
		pGroup = base.photonView.group;
		base.photonView.group = 0;
		base.photonView.RPC("PhotonDeactivePlayer", PhotonTargets.Others, force, headshot);
		base.photonView.group = pGroup;
	}

	[PunRPC]
	public void PhotonDeactivePlayer(Vector3 force, bool headshot)
	{
		if (!base.photonView.isMine)
		{
			PlayerSkin.ActiveRagdoll(force, headshot);
			PlayerSkin.Dead = true;
		}
	}

	public void SetPosition(Vector3 position)
	{
		base.photonView.RPC("PhotonSetPosition", PhotonTargets.All, position);
	}

	[PunRPC]
	private void PhotonSetPosition(Vector3 position)
	{
		if (base.photonView.isMine)
		{
			PlayerInput.FPController.Stop();
			PlayerInput.FPController.SetPosition(position);
		}
		else
		{
			PlayerSkin.SetPosition(position);
		}
	}

	public void SetRotation(Vector3 rotation)
	{
		base.photonView.RPC("PhotonSetRotation", PhotonTargets.All, rotation);
	}

	[PunRPC]
	private void PhotonSetRotation(Vector3 rotation)
	{
		if (base.photonView.isMine)
		{
			PlayerInput.FPCamera.SetRotation(rotation);
		}
		else
		{
			PlayerSkin.SetRotation(rotation);
		}
	}

	public void SpawnPlayer(Vector3 position, Vector3 rotation)
	{
		base.photonView.RPC("PhotonSpawnPlayer", PhotonTargets.All, position, rotation);
	}

	[PunRPC]
	private void PhotonSpawnPlayer(Vector3 position, Vector3 rotation)
	{
		if (base.photonView.isMine)
		{
			PlayerInput.FPController.Stop();
			PlayerInput.FPController.SetPosition(position);
			PlayerInput.FPCamera.SetRotation(rotation);
		}
		else
		{
			PlayerSkin.SetPosition(position);
			PlayerSkin.SetRotation(rotation);
		}
	}

	public void Damage(DamageInfo damageInfo)
	{
		pGroup = base.photonView.group;
		base.photonView.group = 0;
		base.photonView.RPC("PhotonDamage", base.photonView.owner, damageInfo);
		base.photonView.group = pGroup;
	}

	[PunRPC]
	private void PhotonDamage(DamageInfo damageInfo, PhotonMessageInfo info)
	{
		if (info.timestamp + (double)(float)nValue.float05 > PhotonNetwork.time)
		{
			PlayerInput.Damage(damageInfo);
			if (falsePositives >= (int)nValue.int0)
			{
				falsePositives--;
			}
		}
		else
		{
			falsePositives++;
			if (falsePositives >= (int)nValue.int10)
			{
				PhotonNetwork.LeaveRoom();
			}
		}
	}

	public void SetTeam(Team team)
	{
		base.photonView.owner.SetTeam(team);
		int num = AccountManager.GetPlayerSkinSelected(BodyParts.Head);
		int num2 = AccountManager.GetPlayerSkinSelected(BodyParts.Body);
		int num3 = AccountManager.GetPlayerSkinSelected(BodyParts.Legs);
		if (team == Team.Red && (bool)PlayerInput.Zombie)
		{
			num = 99;
			num2 = 99;
			num3 = 99;
		}
		pGroup = base.photonView.group;
		base.photonView.group = 0;
		base.photonView.RPC("PhotonSetTeam", PhotonTargets.All, (byte)team, (byte)num, (byte)num2, (byte)num3);
		base.photonView.group = pGroup;
	}

	[PunRPC]
	private void PhotonSetTeam(byte team, byte head, byte body, byte legs)
	{
		if (base.photonView.isMine)
		{
			PlayerInput.PlayerTeam = (Team)team;
			return;
		}
		PlayerSkin.PlayerTeam = (Team)team;
		PlayerSkin.SetSkin(head, body, legs);
		PlayerSkin.UpdateSkin();
	}

	public void UpdateFireStatValue(int weaponID)
	{
		base.photonView.RPC("PhotonUpdateFireStatValue", PhotonTargets.Others, (byte)weaponID);
	}

	[PunRPC]
	private void PhotonUpdateFireStatValue(byte weaponID)
	{
		if (PlayerSkin.SelectWeapon.WeaponID == weaponID)
		{
			PlayerSkin.SelectWeapon.UpdateFireStat1();
		}
	}

	public static ControllerManager FindController(int id)
	{
		ControllerList.RemoveAll((ControllerManager item) => item == null);
		for (int num = 0; num < ControllerList.Count; num++)
		{
			if (ControllerList[num].photonView.ownerId == id)
			{
				return ControllerList[num];
			}
		}
		return null;
	}
}
