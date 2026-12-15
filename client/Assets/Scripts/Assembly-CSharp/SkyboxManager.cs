using UnityEngine;

[ExecuteInEditMode]
public class SkyboxManager : MonoBehaviour
{
	[Range(0f, 1f)]
	public float TimeDay;

	public bool Moon;

	public bool Stars;

	public bool Sun;

	public bool Clouds;

	public Material SkyboxMaterial;

	public Transform SkyboxCamera;

	public Transform SkyboxCameraParent;

	public GameObject MoonObject;

	public GameObject StarsObject;

	public GameObject SunObject;

	public GameObject CloudsObject;

	private static SkyboxManager instance;

	private void Awake()
	{
		instance = this;
	}

	private void Start()
	{
		if (Application.isPlaying)
		{
			SkyboxMaterial.mainTextureOffset = new Vector2(TimeDay, 0f);
			MoonObject.SetActive(Moon);
			StarsObject.SetActive(Stars);
			SunObject.SetActive(Sun);
			CloudsObject.SetActive(Clouds);
			if (LevelManager.GetSceneName() == "Shooting Range")
			{
				nConsole.AddCommand("timeday", nValueType.Int, SetTimeDay);
			}
		}
	}

	private void Reset()
	{
		SkyboxMaterial.mainTextureOffset = new Vector2(TimeDay, 0f);
	}

	private void OnDisable()
	{
		if (LevelManager.GetSceneName() == "Shooting Range")
		{
			nConsole.Remove("timeday");
		}
	}

	public static Transform GetCamera()
	{
		return (instance == null) ? null : instance.SkyboxCamera;
	}

	/// <summary>
	/// Null when the scene has no SkyboxManager at all (or it has no parent set):
	/// the camera switches call this after every move, and a missing skybox must
	/// not turn a working camera into a NullReferenceException.
	/// </summary>
	public static Transform GetCameraParent()
	{
		return (instance == null) ? null : instance.SkyboxCameraParent;
	}

	private void SetTimeDay(string command, object value)
	{
		TimeDay = 100f / (float)Mathf.Clamp((int)value, 0, 100);
		SkyboxMaterial.mainTextureOffset = new Vector2(TimeDay, 0f);
	}
}
