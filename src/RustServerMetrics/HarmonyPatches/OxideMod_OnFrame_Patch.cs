using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Carbon;
using Facepunch;
using HarmonyLib;

// ReSharper disable InconsistentNaming

namespace RustServerMetrics.HarmonyPatches;

[HarmonyPatch]
public static class OxideMod_OnFrame_Patch
{
	const string OxideCore_AssemblyName = "Carbon.Common";
	const string OxideOxideModType_FullName = "Oxide.Core.OxideMod";

	static Assembly _oxideCoreAssembly = null;
	public static float nextTick = 0f;

	[HarmonyPrepare]
	public static bool Prepare()
	{
#if CARBON3
		// Carbon 3 has no CarbonProcessor.Update to patch; the loader subscribes OnLateUpdate to its scheduler instead.
		return false;
#else
		var assemblies = AppDomain.CurrentDomain.GetAssemblies();
		foreach (var assembly in assemblies)
		{
			if (!string.Equals(assembly.GetName().Name, OxideCore_AssemblyName, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			_oxideCoreAssembly = assembly;

			break;
		}

		if (_oxideCoreAssembly == null)
		{
			return false;
		}

		return true;
#endif
	}

	[HarmonyTargetMethods]
	public static IEnumerable<MethodBase> TargetMethods(Harmony harmonyInstance)
	{
		var assemblies = AppDomain.CurrentDomain.GetAssemblies();
		for (int i = 0; i < assemblies.Length; i++)
		{
			var assembly = assemblies[i];
			if (!string.Equals(assembly.GetName().Name, OxideCore_AssemblyName, StringComparison.OrdinalIgnoreCase)) continue;
			_oxideCoreAssembly = assembly;
			break;
		}

		if (_oxideCoreAssembly == null)
			return Array.Empty<MethodBase>();

		var oxideModType = _oxideCoreAssembly.GetType(OxideOxideModType_FullName, false);

		if (oxideModType == null)
			return Array.Empty<MethodBase>();

		var targetMethod = Type.GetType("Carbon.Managers.CarbonProcessor, Carbon")?
			.GetMethod("Update", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

		if (targetMethod == null)
			return Array.Empty<MethodBase>();

		return [targetMethod];
	}

#if CARBON3
	private static bool _failureLogged;

	/// <summary>
	/// Carbon runs every OnLateUpdate subscriber, Oxide's plugin timers included, inside one try block: a throw here
	/// would skip the subscribers after this one. So nothing leaves this method, and only the first failure is logged.
	/// </summary>
	public static void OnLateUpdate()
	{
		try
		{
			Prefix();
		}
		catch (Exception ex)
		{
			if (_failureLogged) return;
			_failureLogged = true;
			UnityEngine.Debug.LogError($"[ServerMetrics]: Could not read plugin and module times (further failures are not logged): {ex}");
		}
	}
#endif

	[HarmonyPrefix]
	public static void Prefix()
	{
		var time = UnityEngine.Time.time;

		if (nextTick > time)
		{
			return;
		}

		nextTick = time + 1f;

		if (!Community.IsServerInitialized)
		{
			return;
		}

		// Handle Plugins
		{
			var temp = Pool.Get<Dictionary<string, double>>();

			foreach (var plugin in Community.Runtime.Plugins.Plugins)
			{
				temp.Add(plugin.Name, plugin.TotalHookTime.TotalSeconds);
			}

			MetricsLogger.Instance.OnOxidePluginMetrics(temp);

			Pool.FreeUnmanaged(ref temp);
		}

		// Handle Modules
		{
			var temp = Pool.Get<Dictionary<string, double>>();

#if CARBON3
			foreach (var module in Community.Runtime.Modules.All)
			{
				// A repeated name keeps its last value: Add would throw and lose every module's sample.
				temp[module.Name] = module.TotalHookTime.TotalSeconds;
			}
#else
			foreach (var module in Community.Runtime.ModuleProcessor.Modules)
			{
				temp.Add(module.Name, module.TotalHookTime.TotalSeconds);
			}
#endif

			MetricsLogger.Instance.OnCarbonModuleMetrics(temp);

			Pool.FreeUnmanaged(ref temp);
		}
	}
}
