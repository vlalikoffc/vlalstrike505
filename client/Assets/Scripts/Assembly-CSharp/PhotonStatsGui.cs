using UnityEngine;

/// <summary>
/// PUN 1.87 shaped debug window (shift+tab), F5.2 step 2: PUN counted bytes
/// and messages inside PhotonPeer.TrafficStats, which is a closed type in
/// Photon3Unity3D and dies with NetworkingPeer. The window therefore shows
/// what NetClient really knows - state, ping, room and roster - and nothing
/// it would have to make up.
/// </summary>
public class PhotonStatsGui : MonoBehaviour
{
	public bool statsWindowOn = true;

	public bool statsOn = true;

	public bool healthStatsVisible;

	public bool trafficStatsOn;

	public bool buttonsOn;

	public Rect statsRect = new Rect(0f, 100f, 200f, 50f);

	public int WindowId = 100;

	public void Start()
	{
		if (statsRect.x <= 0f)
		{
			statsRect.x = (float)Screen.width - statsRect.width;
		}
	}

	public void Update()
	{
		if (Input.GetKeyDown(KeyCode.Tab) && Input.GetKey(KeyCode.LeftShift))
		{
			statsWindowOn = !statsWindowOn;
			statsOn = true;
		}
	}

	public void OnGUI()
	{
		if (statsWindowOn)
		{
			statsRect = GUILayout.Window(WindowId, statsRect, TrafficStatsWindow, "Net (shift+tab)");
		}
	}

	public void TrafficStatsWindow(int windowID)
	{
		NetClient net = NetClient.Instance;
		if (net == null)
		{
			GUILayout.Label("no client");
		}
		else
		{
			GUILayout.Label("state: " + net.CurrentState);
			GUILayout.Label("ping: " + net.PingMs + " ms");
			GUILayout.Label("room: " + net.RoomId + " " + net.RoomMap);
			GUILayout.Label("players: " + ((net.Players == null) ? 0 : net.Players.Count));
			GUILayout.Label("tick: " + net.TickRate + " Hz");
		}
		if (GUI.changed)
		{
			statsRect.height = 100f;
		}
		GUI.DragWindow();
	}
}
