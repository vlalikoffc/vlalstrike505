using System.Text;
using Beebyte.Obfuscator;
using UnityEngine;

public class UISelectTeam : MonoBehaviour
{
	public UILabel BluePlayersLabel;

	public UILabel RedPlayersLabel;

	public UILabel BlueCountLabel;

	public UILabel RedCountLabel;

	private int redPlayersCount;

	private int bluePlayersCount;

	private int Timer;

	private static UISelectTeam instance;

	private void Awake()
	{
		instance = this;
	}

	public static void OnStart()
	{
		UIPanelManager.ShowPanel("SelectTeam");
		instance.UpdateList();
		instance.Timer = TimerManager.In(0.1f, -1, 0.1f, instance.UpdateList);
	}

	/// <summary>
	/// Team lists come straight from the v8 roster (SPlayers 114) like in 3.7.0,
	/// not from PhotonNetwork.otherPlayers: the roster row is the number the
	/// server counts when it accepts or refuses a team.
	/// </summary>
	private void UpdateList()
	{
		NetClient client = NetClient.Instance;
		if (client == null)
		{
			return;
		}
		redPlayersCount = 0;
		bluePlayersCount = 0;
		StringBuilder red = new StringBuilder();
		StringBuilder blue = new StringBuilder();
		for (int i = 0; i < client.Players.Count; i++)
		{
			NetClient.PlayerInfo info = client.Players[i];
			if (info.Id == client.PlayerId)
			{
				continue;
			}
			if (info.Team == (byte)Team.Blue)
			{
				blue.AppendLine(info.Name);
				bluePlayersCount++;
			}
			else if (info.Team == (byte)Team.Red)
			{
				red.AppendLine(info.Name);
				redPlayersCount++;
			}
		}
		int maxPlayers = MaxPlayers(client);
		BluePlayersLabel.text = blue.ToString();
		RedPlayersLabel.text = red.ToString();
		BlueCountLabel.text = bluePlayersCount + "/" + maxPlayers / 2;
		RedCountLabel.text = redPlayersCount + "/" + maxPlayers / 2;
	}

	[SkipRename]
	public void SelectTeam(int team)
	{
		if (!HasConnectTeam((Team)team))
		{
			return;
		}
		NetClient client = NetClient.Instance;
		if (client != null && client.IsReady)
		{
			// CTeam: the server decides the final team and answers with SPlayers
			// (and a respawn). The local side applies the same choice right away
			// so the HUD and friendly-fire checks are not stale for a round trip.
			client.SendTeam((byte)team);
			GameManager.OnSelectTeam((Team)team);
			TimerManager.Cancel(Timer);
			return;
		}
		GameManager.OnSelectTeam((Team)team);
		TimerManager.Cancel(Timer);
	}

	private bool HasConnectTeam(Team team)
	{
		int maxPlayers = MaxPlayers(NetClient.Instance);
		switch (team)
		{
		case Team.Blue:
			if (bluePlayersCount - redPlayersCount >= 1)
			{
				return false;
			}
			if (maxPlayers / 2 == bluePlayersCount)
			{
				return false;
			}
			return true;
		case Team.Red:
			if (redPlayersCount - bluePlayersCount >= 1)
			{
				return false;
			}
			if (maxPlayers / 2 == redPlayersCount)
			{
				return false;
			}
			return true;
		default:
			return false;
		}
	}

	/// <summary>Room slots: the v8 room row first, PUN room as the offline fallback.</summary>
	private static int MaxPlayers(NetClient client)
	{
		if (client != null && client.RoomMaxPlayers > 0)
		{
			return client.RoomMaxPlayers;
		}
		if (PhotonNetwork.room != null && PhotonNetwork.room.MaxPlayers > 0)
		{
			return PhotonNetwork.room.MaxPlayers;
		}
		return 12;
	}
}
