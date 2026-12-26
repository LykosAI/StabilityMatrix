namespace StabilityMatrix.Core.Models.Rocm;

/// <summary>
/// Shared ROCm profile for InvokeAI.
/// </summary>
public class InvokeAiRocmProfile : RocmPackageProfile
{
    public static RocmPackageProfile Default { get; } = new InvokeAiRocmProfile();
}
