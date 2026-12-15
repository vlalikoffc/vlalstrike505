using System;
using System.Collections.Generic;
using Beebyte.Obfuscator;
using UnityEngine;

public class mQuickPlay : MonoBehaviour
{
	public GameMode SelectMode;

	public UIPopupList SelectModePopupList;

	public UIPopupList SelectMapPopupList;

	public GameObject SelectedMaxPlayers;

	public UILabel[] MaxPlayersList;

	public UIGrid Grid;

	private int MaxPlayers;

	private RoomInfo SelectRoom;

	private bool defaultMaxPlayers = true;

	private static mQuickPlay instance;

	private void Start()
	{
		instance = this;
	}

	[SkipRename]
	public void Open()
	{
		SelectModePopupList.Clear();
		SelectModePopupList.AddItem("Any");
		GameMode[] gameModeList = GameModeManager.GetGameModeList();
		for (int i = 0; i < gameModeList.Length; i++)
		{
			SelectModePopupList.AddItem(gameModeList[i].ToString());
		}
		SelectModePopupList.value = SelectModePopupList.items[0];
		UpdateMaps();
	}

	private void UpdateMaps()
	{
		if (SelectModePopupList.value == "Any")
		{
			SelectMapPopupList.transform.parent.gameObject.SetActive(false);
		}
		else
		{
			SelectMapPopupList.transform.parent.gameObject.SetActive(true);
			List<string> gameModeScenes = LevelManager.GetGameModeScenes((GameMode)(int)Enum.Parse(typeof(GameMode), SelectModePopupList.value));
			SelectMapPopupList.Clear();
			SelectMapPopupList.AddItem(Localization.Get("Any"));
			for (int i = 0; i < gameModeScenes.Count; i++)
			{
				SelectMapPopupList.AddItem(gameModeScenes[i]);
			}
			SelectMapPopupList.value = SelectMapPopupList.items[0];
		}
		Grid.repositionNow = true;
	}

	[SkipRename]
	public void OnSelectGameMode()
	{
		UpdateMaps();
		if (SelectModePopupList.value != "Any" && SelectMapPopupList.value != "Any")
		{
			SelectMode = (GameMode)(int)Enum.Parse(typeof(GameMode), SelectModePopupList.value);
			mServerSettings.Check(SelectMode, SelectMapPopupList.value);
		}
		else
		{
			SetDefaultMaxPlayers();
		}
	}

	[SkipRename]
	public void OnSelectMap()
	{
		if (SelectModePopupList.value != "Any" && SelectMapPopupList.value != "Any")
		{
			mServerSettings.Check(SelectMode, SelectMapPopupList.value);
		}
		else
		{
			SetDefaultMaxPlayers();
		}
	}

	[SkipRename]
	public void SetMaxPlayer(GameObject go)
	{
		if (go.name == "-")
		{
			MaxPlayers = 0;
		}
		else
		{
			MaxPlayers = int.Parse(go.name);
		}
		TweenPosition.Begin(SelectedMaxPlayers, 0.2f, go.transform.localPosition);
	}

	[SkipRename]
	public void SetDefaultMaxPlayers()
	{
		if (!defaultMaxPlayers)
		{
			SetMaxPlayers(new int[5] { 4, 6, 8, 10, 12 });
			defaultMaxPlayers = true;
		}
	}

	[SkipRename]
	public void SetMaxPlayers(int[] list)
	{
		if (list.Length > 5)
		{
			Debug.LogError("Max list <=5");
			return;
		}
		defaultMaxPlayers = false;
		for (int i = 0; i < instance.MaxPlayersList.Length; i++)
		{
			MaxPlayersList[i].cachedGameObject.SetActive(false);
		}
		for (int j = 0; j < list.Length; j++)
		{
			MaxPlayersList[j].cachedGameObject.SetActive(true);
			MaxPlayersList[j].cachedGameObject.name = list[j].ToString();
			MaxPlayersList[j].text = list[j].ToString();
		}
		SetMaxPlayer(MaxPlayersList[0].cachedGameObject);
	}

	[SkipRename]
	public void QuickPlay()
	{
		mPopUp.ShowText(Localization.Get("Search Server") + "...");
		TimerManager.In(0.2f + UnityEngine.Random.value, () =>
		{
			SelectServer(SelectModePopupList.value, SelectMapPopupList.value, MaxPlayers);
		});
	}

	private void SelectServer(string mode, string map, int maxPlayers)
	{
		RoomInfo[] roomList = NetRoomRows.BuildFrom(NetClient.Instance);
		List<RoomInfo> list = new List<RoomInfo>();
		for (int i = 0; i < roomList.Length; i++)
		{
			if (string.IsNullOrEmpty(roomList[i].GetPassword()) && roomList[i].PlayerCount != roomList[i].MaxPlayers && (mode == "Any" || roomList[i].GetGameMode().ToString() == mode) && (map == Localization.Get("Any") || roomList[i].GetSceneName() == map || mode == "Any") && (maxPlayers == 0 || roomList[i].MaxPlayers == maxPlayers))
			{
				list.Add(roomList[i]);
			}
		}
		if (list.Count == 0)
		{
			mPopUp.HideAll("Server");
			mPopUp.ShowPopup(Localization.Get("The server with the selected data was not found. You want to create your own server?"), Localization.Get("Search Server"), Localization.Get("No"), () =>
			{
				mPopUp.HideAll("Server");
			}, Localization.Get("Yes"), () =>
			{
				mCreateServer.OpenPanel();
				mPopUp.HideAll("CreateServer");
			});
			return;
		}
		if (maxPlayers == 0)
		{
			SelectRoom = list[UnityEngine.Random.Range(0, list.Count)];
		}
		else
		{
			list.Sort(SortByPlayerCount);
			int playerCount = list[0].PlayerCount;
			for (int num = 0; num < list.Count; num++)
			{
				if (list[num].PlayerCount != playerCount)
				{
					list.RemoveAt(num);
					num = 0;
				}
			}
			SelectRoom = list[UnityEngine.Random.Range(0, list.Count)];
		}
		mPhotonSettings.OnJoinServer(SelectRoom);
	}

	public static int SortByPlayerCount(RoomInfo a, RoomInfo b)
	{
		return b.PlayerCount.CompareTo(a.PlayerCount);
	}
}
