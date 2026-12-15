using System.Collections.Generic;
using System.Linq;
using Beebyte.Obfuscator;
using Photon;
using UnityEngine;

public class mFriendsManager : PunBehaviour
{
	public UIPopupList categoryList;

	public UIGrid grid;

	public GameObject info;

	public UILabel infoOnlineLabel;

	public UILabel infoPlayerLabel;

	public UILabel infoServerLabel;

	public UILabel infoModeLabel;

	public UILabel infoMapLabel;

	public UILabel infoPlayersLabel;

	public UILabel infoPasswordLabel;

	public GameObject infoConnectButton;

	public UILabel container;

	private FriendInfo selectFriend;

	private List<UILabel> activeContainers = new List<UILabel>();

	private List<UILabel> deactiveContainers = new List<UILabel>();

	private void Start()
	{
		PhotonClassesManager.Add(this);
	}

	public static void Init()
	{
	}

	public override void OnUpdatedFriendList()
	{
		if (PlayerPrefs.GetInt("FriendNotification") == 0)
		{
			return;
		}
		List<string> list = new List<string>();
		for (int i = 0; i < PhotonNetwork.Friends.Count; i++)
		{
			if (PhotonNetwork.Friends[i].IsOnline)
			{
				list.Add(PhotonNetwork.Friends[i].Name);
			}
		}
		if (list.Count == 1)
		{
			UIToast.Show(Localization.Get("Friend") + ": " + list[0] + " " + Localization.Get("Online").ToLower());
		}
		else if (list.Count > 1)
		{
			UIToast.Show(Localization.Get("Friends") + ": " + list.Count + "/" + PhotonNetwork.Friends.Count + " " + Localization.Get("Online").ToLower());
		}
	}

	[SkipRename]
	public void Open()
	{
		UpdateList();
	}

	[SkipRename]
	public void SelectCategory()
	{
		UpdateList();
	}

	[SkipRename]
	public void Connect()
	{
		if (!selectFriend.IsInRoom)
		{
			return;
		}
		RoomInfo room = GetRoom(selectFriend.Room);
		if (room == null)
		{
			return;
		}
		if (string.IsNullOrEmpty(room.GetPassword()))
		{
			if (room.PlayerCount == room.MaxPlayers)
			{
				mPopUp.ShowPopup(Localization.Get("Do you want to queue up this server?"), Localization.Get("Queue"), Localization.Get("No"), () =>
				{
					mPopUp.HideAll();
				}, Localization.Get("Yes"), () =>
				{
					mPhotonSettings.OnQueueServer(room);
				});
			}
			else
			{
				mPhotonSettings.OnJoinServer(room);
			}
			return;
		}
		mPopUp.ShowInput(string.Empty, Localization.Get("Password"), 4, UIInput.KeyboardType.NumberPad, null, null, Localization.Get("Back"), () =>
		{
			mPopUp.HideAll();
		}, "Ok", () =>
		{
			if (room.GetPassword() == mPopUp.GetInputText())
			{
				if (room.PlayerCount == room.MaxPlayers)
				{
					mPopUp.ShowPopup(Localization.Get("Do you want to queue up this server?"), Localization.Get("Queue"), Localization.Get("No"), () =>
					{
						mPopUp.HideAll();
					}, Localization.Get("Yes"), () =>
					{
						mPhotonSettings.OnQueueServer(room);
					});
				}
				else
				{
					mPhotonSettings.OnJoinServer(room);
				}
			}
			else
			{
				UIToast.Show(Localization.Get("Password is incorrect"));
			}
		});
	}

	private RoomInfo GetRoom(string name)
	{
		RoomInfo[] roomList = NetRoomRows.BuildFrom(NetClient.Instance);
		for (int i = 0; i < roomList.Length; i++)
		{
			if (roomList[i].Name == name)
			{
				return roomList[i];
			}
		}
		return null;
	}

	[SkipRename]
	public void DeletePlayer()
	{
		mPopUp.ShowPopup(Localization.Get("Do you want to remove") + ": " + selectFriend.Name, Localization.Get("Delete"), Localization.Get("No"), () =>
		{
			mPopUp.HideAll();
		}, Localization.Get("Yes"), () =>
		{
			mPopUp.HideAll();
			RemoveFriend(selectFriend.Name);
			Init();
			info.SetActive(false);
			mPopUp.HideAll();
			UpdateList();
		});
	}

	[SkipRename]
	public void SelectPlayer(UILabel lbl)
	{
		selectFriend = null;
		for (int i = 0; i < PhotonNetwork.Friends.Count; i++)
		{
			if (PhotonNetwork.Friends[i].Name == lbl.text)
			{
				selectFriend = PhotonNetwork.Friends[i];
				break;
			}
		}
		if (selectFriend == null)
		{
			return;
		}
		info.SetActive(true);
		infoOnlineLabel.text = Localization.Get((!selectFriend.IsOnline) ? "Offline" : "Online");
		infoOnlineLabel.color = ((!selectFriend.IsOnline) ? new Color32(220, 0, 0, byte.MaxValue) : new Color32(0, 220, 0, byte.MaxValue));
		infoPlayerLabel.text = selectFriend.Name;
		infoServerLabel.text = Localization.Get("Server") + ": " + ((!selectFriend.IsInRoom) ? "-" : selectFriend.Room);
		if (selectFriend.IsInRoom)
		{
			RoomInfo room = GetRoom(selectFriend.Room);
			if (room != null)
			{
				infoModeLabel.text = Localization.Get("Mode") + ": " + Localization.Get(room.GetGameMode().ToString());
				infoMapLabel.text = Localization.Get("Map") + ": " + room.GetSceneName();
				infoPlayersLabel.text = Localization.Get("Players") + ": " + room.PlayerCount + "/" + room.MaxPlayers;
				infoPasswordLabel.text = Localization.Get("Password") + ": " + ((!string.IsNullOrEmpty(room.GetPassword())) ? "+" : "-");
				infoConnectButton.SetActive(true);
			}
		}
		else
		{
			infoModeLabel.text = Localization.Get("Mode") + ": -";
			infoMapLabel.text = Localization.Get("Map") + ": -";
			infoPlayersLabel.text = Localization.Get("Players") + ": -";
			infoPasswordLabel.text = Localization.Get("Password") + ": -";
			infoConnectButton.SetActive(false);
		}
	}

	[SkipRename]
	public void Add()
	{
		mPopUp.ShowInput(string.Empty, Localization.Get("Friend"), 15, UIInput.KeyboardType.Default, null, () =>
		{
			string inputText = mChangeName.UpdateSymbols(mPopUp.GetInputText(), true);
			mPopUp.SetInputText(inputText);
		}, Localization.Get("Back"), () =>
		{
			mPopUp.HideAll();
		}, "Ok", () =>
		{
			AddFriend(mPopUp.GetInputText());
			Init();
			mPopUp.HideAll();
		});
	}

	private void UpdateList()
	{
		DeactiveAll();
		if (PhotonNetwork.Friends == null || PhotonNetwork.Friends.Count == 0)
		{
			return;
		}
		for (int i = 0; i < PhotonNetwork.Friends.Count; i++)
		{
			switch (categoryList.value)
			{
			case "All":
				GetContainer().text = PhotonNetwork.Friends[i].Name;
				break;
			case "Online":
				if (PhotonNetwork.Friends[i].IsOnline)
				{
					GetContainer().text = PhotonNetwork.Friends[i].Name;
				}
				break;
			case "Offline":
				if (!PhotonNetwork.Friends[i].IsOnline)
				{
					GetContainer().text = PhotonNetwork.Friends[i].Name;
				}
				break;
			}
		}
		grid.repositionNow = true;
	}

	private UILabel GetContainer()
	{
		if (deactiveContainers.Count != 0)
		{
			UILabel uILabel = deactiveContainers[0];
			deactiveContainers.RemoveAt(0);
			uILabel.cachedGameObject.SetActive(true);
			activeContainers.Add(uILabel);
			return uILabel;
		}
		GameObject gameObject = NGUITools.AddChild(grid.gameObject, container.cachedGameObject);
		gameObject.SetActive(true);
		UILabel component = gameObject.GetComponent<UILabel>();
		activeContainers.Add(component);
		return component;
	}

	private void DeactiveAll()
	{
		for (int i = 0; i < activeContainers.Count; i++)
		{
			activeContainers[i].cachedGameObject.SetActive(false);
			deactiveContainers.Add(activeContainers[i]);
		}
		activeContainers.Clear();
	}

	public static List<string> GetFriends()
	{
		if (!PlayerPrefs.HasKey("Friends"))
		{
			return new List<string>();
		}
		string text = PlayerPrefs.GetString("Friends");
		List<string> list = text.Split("#"[0]).ToList();
		while (list.Count >= 20)
		{
			list.RemoveAt(0);
		}
		return list;
	}

	public static void AddFriend(string friend)
	{
		List<string> friends = GetFriends();
		if (friends.Count >= 20)
		{
			UIToast.Show("Max 20");
		}
		else if (!friends.Contains(friend) && !(AccountManager.instance.Data.AccountName == friend))
		{
			friends.Add(friend);
			PlayerPrefs.SetString("Friends", string.Join("#", friends.ToArray()));
		}
	}

	public static void RemoveFriend(string friend)
	{
		List<string> friends = GetFriends();
		if (friends.Remove(friend))
		{
			PlayerPrefs.SetString("Friends", string.Join("#", friends.ToArray()));
		}
	}
}
