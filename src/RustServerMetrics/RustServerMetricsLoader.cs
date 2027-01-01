using System.Collections.Generic;
using System.Reflection;
#if CARBON3
using Carbon;
using Carbon.Events;
#else
using API.Assembly;
using API.Events;
#endif
using HarmonyLib;
using UnityEngine;

namespace RustServerMetrics;

public class RustServerMetricsLoader : IModulePackage
{
    public static bool __serverStarted = false;
    
    public static Harmony __harmonyInstance;
    
    public static List<Harmony> __modTimeWarningsHarmonyInstances = [];

	// Both builds share one file name, so the load line says which one is running.
#if CARBON3
	private const string BuiltFor = "Carbon 3";
#else
	private const string BuiltFor = "Carbon 2";
#endif

	public void Awake(System.EventArgs args)
	{
		Carbon.Logger.Log($"[ServerMetrics]: Carbon Community version {typeof(RustServerMetricsLoader).Assembly.GetName().Version} [module, built for {BuiltFor}]");
	}

	public void OnLoaded(System.EventArgs args)
	{
		if (!Bootstrap.bootstrapInitRun)
			return;

		Carbon.Community.Runtime.Events.Subscribe(CarbonEvent.HookValidatorRefreshed, _ =>
		{
			Carbon.Components.Harmony.PatchAll(Assembly.GetExecutingAssembly());

			MetricsLogger.Initialize();

#if CARBON3
			// This event can fire more than once; keep a single subscription.
			Carbon.Community.Runtime.Scheduler.OnLateUpdate -= HarmonyPatches.OxideMod_OnFrame_Patch.OnLateUpdate;
			Carbon.Community.Runtime.Scheduler.OnLateUpdate += HarmonyPatches.OxideMod_OnFrame_Patch.OnLateUpdate;
#endif
		});
	}

	public void OnUnloaded(System.EventArgs args)
	{
		MetricsLogger.IsReady = false;

#if CARBON3
		// Carbon may already be shutting down: a throw here would skip the unpatching below.
		var scheduler = Carbon.Community.Runtime?.Scheduler;
		if (scheduler != null)
		{
			scheduler.OnLateUpdate -= HarmonyPatches.OxideMod_OnFrame_Patch.OnLateUpdate;
		}
#endif

		__harmonyInstance?.UnpatchAll();
		foreach (var instance in __modTimeWarningsHarmonyInstances)
		{
			instance?.UnpatchAll();
		}

		if (MetricsLogger.Instance != null)
		{
			Object.DestroyImmediate(MetricsLogger.Instance);
		}
	}
}
