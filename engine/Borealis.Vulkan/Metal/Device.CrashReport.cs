using System.Threading;

namespace Borealis.Vulkan;

/// <summary>
/// What a lost device's report found, the parts worth a crash tag: the call that saw the loss, the driver's fault type
/// (<c>unavailable</c> on Metal, which reports none), the shader blamed (empty: Metal blames none), and whether video memory
/// was over or within 5% of the budget. As native's <c>GpuCrashSummary_t</c>.
/// </summary>
public readonly record struct GpuCrashSummary( string FailingCall, string FaultType, string Shader, bool VramOverBudget, bool VramNearBudget );

/// <summary>
/// A lost device's report (<see cref="Device.ReportLoss"/>): the one-line verdict first (<see cref="Conclusion"/>), the whole
/// report (<see cref="Diagnostics"/>, the conclusion included), and what it found for the crash tags (<see cref="Summary"/>).
/// </summary>
public sealed class GpuCrashReport
{
	/// <summary>The whole report, the conclusion included.</summary>
	public string Diagnostics { get; init; }

	/// <summary>The verdict: what the evidence adds up to.</summary>
	public string Conclusion { get; init; }

	/// <summary>What the report found, for the crash tags and fingerprint.</summary>
	public GpuCrashSummary Summary { get; init; }
}

public sealed unsafe partial class Device
{
	readonly ICrashReporter crashReporter;

	/// <summary>Where the device's crash diagnostics go (<see cref="DeviceOptions.CrashReporter"/>), or null.</summary>
	public ICrashReporter CrashReporter => crashReporter;

	int lossReported;
	GpuCrashReport lossReport;
	readonly object lostLock = new();

	/// <summary>A lost device's report is in the crash reports at most once, however many times it's asked for.</summary>
	public bool LossReported => Volatile.Read( ref lossReported ) != 0;

	/// <summary>
	/// Build the device-loss report once the device is lost and, the first time, send it to the crash reporter: a
	/// <c>gpu_crash</c> breadcrumb, the tags <c>gpu_crash_call</c>, <c>gpu_crash_fault</c> and <c>gpu_vram_over_budget</c>, the
	/// fingerprint, then the report itself. Null while the device isn't lost.
	/// </summary>
	public GpuCrashReport ReportLoss( Func<string, string> shaderSource = null )
	{
		if ( !IsLost ) return null;
		lock ( lostLock )
		{
			lossReport ??= BuildCrashReport();
			if ( Interlocked.Exchange( ref lossReported, 1 ) == 0 ) SendCrashReport( lossReport );
			return lossReport;
		}
	}

	GpuCrashReport BuildCrashReport()
	{
		var (used, budget) = DeviceLocalMemory();
		var over = budget > 0 && used > budget;
		var near = !over && budget > 0 && used * 20 >= budget * 19;
		var verdict = IsHung ? "The Metal GPU stopped answering: the work submitted didn't finish in time." : "A Metal command buffer finished with an error.";
		var diagnostics = $"{verdict}\n"
			+ $"Adapter: {Adapter.Name}, {Adapter.ApiVersion}, {Adapter.DriverVersion}\n"
			+ $"Video memory: {used / 1048576.0:F0} MiB of {budget / 1048576.0:F0} MiB budget\n"
			+ LostReport;

		return new GpuCrashReport
		{
			Conclusion = verdict,
			Diagnostics = diagnostics,
			Summary = new GpuCrashSummary( IsHung ? "MTL4CommandQueue wait" : "MTL4CommandQueue commit", "unavailable", "", over, near ),
		};
	}

	void SendCrashReport( GpuCrashReport report )
	{
		if ( crashReporter is not { } reporter ) return;
		var summary = report.Summary;

		reporter.Breadcrumb( "gpu_crash", report.Diagnostics );
		reporter.SetTag( "gpu_crash_call", summary.FailingCall );
		reporter.SetTag( "gpu_crash_fault", summary.FaultType );
		reporter.SetTag( "gpu_vram_over_budget", summary.VramOverBudget ? "yes" : summary.VramNearBudget ? "near" : "no" );
		if ( summary.VramOverBudget ) reporter.SetFingerprint( "gpu_crash", "vram_over_budget" );
		else reporter.SetFingerprint( "gpu_crash", summary.FaultType, summary.FailingCall );
		reporter.Send( $"GPU crash: {summary.FailingCall} ({summary.FaultType})" );
	}

	/// <summary>Native's <c>gpu_vendor</c> tag for a PCI vendor ID.</summary>
	public static string VendorTag( uint vendorId ) => vendorId switch
	{
		0x10DE => "nvidia",
		0x1002 or 0x1022 => "amd",
		0x8086 => "intel",
		0x5143 => "qualcomm",
		0x106B => "apple",
		_ => "other",
	};

	/// <summary>
	/// Report a device that couldn't be made, or a window that couldn't get a swap chain: <paramref name="failure"/>'s stage,
	/// the call that failed and why, and each GPU looked at with what it lacked
	/// (<see cref="ReportStartupFailure(string, string, IReadOnlyList{GpuAdapterProblem}, ICrashReporter, bool, string, string, bool)"/>).
	/// </summary>
	public static void ReportStartupFailure( GpuException failure, ICrashReporter reporter, bool send = true, bool exiting = true )
		=> ReportStartupFailure( failure.Stage ?? "device", failure.Message, failure.Adapters, reporter, send, failure.Call, StartupReason( failure ), exiting );

	/// <summary>
	/// Record each adapter's startup problem in a <c>gpu_startup</c> breadcrumb and tag the failure: <c>gpu_startup_failure</c>
	/// (the stage), <c>gpu_startup_call</c>, <c>gpu_startup_reason</c> (what was missing), and the first adapter's
	/// <c>gpu_vendor</c>, <c>gpu_device_id</c> and <c>gpu_driver</c>. Set <paramref name="send"/> to send a report grouped by
	/// stage, call and reason; one that isn't <paramref name="exiting"/> clears its fingerprint after, as the process goes on.
	/// </summary>
	public static void ReportStartupFailure( string stage, string message, IReadOnlyList<GpuAdapterProblem> adapters, ICrashReporter reporter, bool send = true, string call = null, string reason = null, bool exiting = true )
	{
		var first = adapters.Count > 0 ? adapters[0] : null;
		reason = TagValue( reason ?? MissingKey( first?.Missing ?? message ) );
		var text = new System.Text.StringBuilder( $"Borealis.Vulkan couldn't start ({stage}): {message}\n" );
		text.Append( $"Failing call: {call ?? "unknown"}, reason: {reason}\n" );
		foreach ( var a in adapters ) text.Append( $"Adapter: {a.Name} (vendor 0x{a.VendorId:X4} device 0x{a.DeviceId:X4}), driver {a.DriverVersion}, {a.ApiVersion}: {a.Missing}\n" );

		reporter.Breadcrumb( "gpu_startup", text.ToString() );
		reporter.SetTag( "gpu_startup_failure", stage );
		reporter.SetTag( "gpu_startup_call", call ?? "unknown" );
		reporter.SetTag( "gpu_startup_reason", reason );

		// Without a GPU named, what the device tagged when it chose one stays
		if ( first is not null )
		{
			reporter.SetTag( "gpu_vendor", VendorTag( first.VendorId ) );
			reporter.SetTag( "gpu_device_id", $"0x{first.VendorId:X4}:0x{first.DeviceId:X4}" );
			reporter.SetTag( "gpu_driver", first.DriverVersion );
		}

		if ( !send ) return;
		reporter.SetFingerprint( "gpu_startup", stage, call is null ? reason : $"{call}: {reason}" );
		reporter.Send( $"Borealis.Vulkan couldn't start ({stage}): {(first is null ? message : $"{first.Name}: {first.Missing}")}", exiting );
		if ( !exiting ) reporter.SetFingerprint( null );
	}

	/// <summary>Why a startup failed, for its tag: Metal has no result code, so what the first GPU lacked (or the message).</summary>
	static string StartupReason( GpuException failure ) => MissingKey( failure.Adapters.Count > 0 ? failure.Adapters[0].Missing : failure.Message );

	/// <summary>Normalize device-specific limits so equivalent startup failures group together.</summary>
	static string MissingKey( string missing ) => System.Text.RegularExpressions.Regex.Replace( missing ?? "", @"\b\d+\b", "N" );

	/// <summary>A tag's value as the crash reporter keeps it: at most 200 characters.</summary>
	static string TagValue( string value ) => value is { Length: > 200 } ? value[..200] : value;

	/// <summary>
	/// Make the GPU fault on purpose, to check what a real fault reports. Metal has no way to: it needs a buffer address
	/// the device rejects, which Metal doesn't report.
	/// </summary>
	public SyncPoint ForceGpuFault( ulong address = 0 ) => throw new NotSupportedException( "Forcing a GPU fault isn't supported on Metal" );
}
