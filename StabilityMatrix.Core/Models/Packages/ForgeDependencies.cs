using StabilityMatrix.Core.Python;

namespace StabilityMatrix.Core.Models.Packages;

internal sealed record ForgeDependencies(string Clip, string Setuptools)
{
    // Legacy CLIP imports pkg_resources.packaging, removed in setuptools 70.
    internal static ForgeDependencies Legacy { get; } =
        new(
            "https://github.com/openai/CLIP/archive/d50d76daa670286dd6cacf3bcd80b5e4823fc8e1.zip",
            "setuptools==69.5.1"
        );

    internal static ForgeDependencies PrepareReforge(string installLocation, PyVersion? pythonVersion)
    {
        var requirements = new PipInstallArgs().WithParsedFromRequirementsTxt(
            File.ReadAllText(Path.Combine(installLocation, "requirements_versions.txt"))
        );
        const string gradioPin = "gradio==";
        if (
            !requirements.Arguments.Any(arg =>
                arg.Value.StartsWith(gradioPin, StringComparison.OrdinalIgnoreCase)
                && Version.TryParse(arg.Value.AsSpan(gradioPin.Length), out var version)
                && version.Major >= 4
            )
        )
            return Legacy;

        var setuptools = requirements.Arguments.Single(arg =>
            arg.Value.StartsWith("setuptools>=", StringComparison.OrdinalIgnoreCase)
        );

        // The ComfyUI backend needs a separate venv from Gradio 3. Directory.Move refuses collisions.
        var venv = Path.Combine(installLocation, "venv");
        var packages = Path.Combine(venv, UvVenvRunner.GetRelativeSitePackagesPath(pythonVersion));
        if (
            Directory.Exists(packages)
            && Directory.EnumerateDirectories(packages, "gradio-3.*.dist-info").Any()
        )
            Directory.Move(venv, Path.Combine(installLocation, "venv-gradio3"));

        return new ForgeDependencies(
            "https://github.com/openai/CLIP/archive/d05afc436d78f1c48dc0dbf8e5980a9d471f35f6.zip",
            setuptools.Value
        );
    }
}
