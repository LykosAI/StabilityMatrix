# Hardware Support

Stability Matrix runs image and video generation packages on top of PyTorch, and PyTorch needs a compute backend that matches your GPU. This page breaks down which GPUs and platforms each backend targets, what Stability Matrix does automatically when it detects your hardware, the known caveats, and which packages expose each backend.

[`Section Overview`](overview.md) | [`Home`](../README.md)

## Table of Contents

- [How Backends Are Chosen](#how-backends-are-chosen)
- [NVIDIA (CUDA)](#nvidia-cuda)
- [AMD (ROCm)](#amd-rocm)
- [AMD on Windows (ZLUDA and DirectML)](#amd-on-windows-zluda-and-directml)
- [Intel (IPEX)](#intel-ipex)
- [Apple Silicon (MPS)](#apple-silicon-mps)
- [CPU Fallback](#cpu-fallback)
- [What's Next](#whats-next)

---

## How Backends Are Chosen

Each package declares the set of PyTorch backends it supports, and Stability Matrix pre-selects a recommended one from your detected hardware. The general order of preference is CUDA for NVIDIA, then native ROCm for supported AMD GPUs, then ZLUDA (Windows AMD), then IPEX (Intel), then DirectML (Windows AMD), and finally CPU as a last resort. Individual packages can override this order. If a package does not support your detected GPU, the recommended default falls back to CPU. For packages that use Stability Matrix's ROCm installation path, ROCm is pre-selected only when the ROCm compatibility check reports a compatible AMD GPU.

The backend is chosen at install time from the **PyTorch Index** dropdown, and can be changed afterward from the package's **Python Packages** dialog. See [Selecting a Hardware Backend](../package-manager/installing-packages.md#selecting-a-hardware-backend) for where these options live in the UI.

The lists below describe what the code checks for. Because hardware detection works off GPU names and compute capability, treat any GPU model boundaries as guidance rather than a hard guarantee: some GPUs work with manual configuration even when a badge is not shown, and some edge-case cards may need extra setup.

## NVIDIA (CUDA)

- **Platforms:** Windows and Linux.
- **GPUs:** NVIDIA GPUs are detected by name (including Tesla-branded cards). Compute-capability thresholds the code reasons about include legacy GPUs (compute capability below 7.5, roughly pre-Turing), Ampere-or-newer (8.6 and up), and Blackwell (12.0 and up).
- **What Stability Matrix does automatically:**
  - Installs PyTorch from the CUDA index. The current default is the CUDA 13.0 wheel index (`cu130`); GPUs flagged as legacy NVIDIA fall back to an older CUDA 12.6 index (`cu126`) for ComfyUI installs.
  - For Windows systems with an Ampere-or-newer GPU, ComfyUI exposes an optional **Install Triton and SageAttention** command for faster attention.
  - `xformers` is added on CUDA (and ZLUDA) installs when a package requests it.
- **Caveats:**
  - The `cu130` wheels require an NVIDIA driver of version 580 or newer. ComfyUI checks the installed driver on launch and warns if it is older than 580.x while `cu130` torch is installed, suggesting either a driver update or manually downgrading to an older torch index such as `cu128`.
  - Turing (RTX 2000-series) or newer is the practical recommendation; older cards may still work but are treated as legacy.
- **Packages:** CUDA is the most broadly supported backend. Every inference package that lists a GPU backend supports CUDA, and CUDA-only packages include Fooocus, SimpleSDXL, ForgeClassic, FramePack, and the training tools (Kohya's GUI, FluxGym, AI Toolkit).

## AMD (ROCm)

Native ROCm is available on both Windows and Linux through Stability Matrix's ROCm support. Stability Matrix installs ROCm into the package venv, so a system-level ROCm runtime and SDK is not required on Linux, and HIP SDK is not needed for Windows.

- **Platforms:** Linux and Windows. ROCm support in Stability Matrix is experimental on both platforms, and the Windows path may be more prone to bugs, crashes, or other issues than the Linux path. This experimental designation will change over time as ROCm stability improves and upstream WebUI package support becomes more widespread.
- **GPUs:** AMD GPUs with a driver-reported `gfx` target. Stability Matrix selects ROCm as the default backend when the compatibility check reports a supported AMD GPU and either the **Default GPU** setting is set to an AMD card or the system has no NVIDIA GPU. Stability Matrix reads the `gfx` target reported by the driver and checks the official AMD ROCm repository for a matching device package before installing. Common families include:
  - **RDNA4:** `gfx120x` (e.g. RX 9070, RX 9060 families).
  - **RDNA3 / RDNA3.5:** `gfx110x` (RDNA3 desktop and mobile) and `gfx115x` (RDNA3.5 APUs such as the 890M / 8060S / Z2 Extreme families).
  - **Older architectures:** `gfx101x` (RDNA1), `gfx103x` (RDNA2, except the unsupported 2-CU integrated parts noted below), CDNA1 (`gfx908`), plus Vega/GCN5 (`gfx900`, `gfx906`).

Pre-Vega GPUs (`gfx8xx` and older, including Polaris cards such as the RX 400 and 500 series, earlier GCN models, and TeraScale GPUs) and weak integrated GPUs (Vega iGPUs in Ryzen 5000 series and older APUs `gfx902`, `gfx909`, `gfx90c`, and 2-CU RDNA2 iGPUs such as those in Ryzen 7000 and 9000 series CPUs and the Radeon 610M `gfx1036`, `gfx1037`) are not supported.

Some weak integrated parts, including `gfx1036` and `gfx90c`, have ROCm builds, but Stability Matrix treats them as ROCm-incompatible by design because their compute and memory are too limited. A manually installed ROCm PyTorch in a package environment is not managed by Stability Matrix, its ROCm launch defaults are not applied, and a package update can replace it. Launching an already installed package is not blocked.

Modern architectures include RDNA3 and newer targets (including future AMD GPUs) plus CDNA 2 and newer Instinct targets (`gfx90a`, `gfx942`, `gfx950`); older architectures are treated as legacy and use a more conservative attention path.

**What Stability Matrix does automatically:**

- Detects the `gfx` target from the driver (KFD 'Kernel Fusion Driver' on Linux, OpenCL on Windows) and selects the matching adapter.
- Installs a self-contained ROCm PyTorch build (Torch, Torchvision, Torchaudio, the ROCm runtime and core SDK, and GPU libraries and kernels) into the package venv from the official AMD ROCm stable repository (`https://stable.repo.amd.com/rocm/whl-next/`) as device-specific wheels (`torch[device-gfxNNNN]`).
- Vega-based dedicated graphics cards (`gfx900` / `gfx906`) pull from the official AMD ROCm nightly repository (`https://nightly.repo.amd.com/rocm/whl-next/`) instead, since those architecture builds are currently published only there. The stability and functionality of Vega support is untested by Stability Matrix developers and maintainers, and is not validated by AMD, therefore may be prone to unforeseen breakage or issues.
- Applies a baseline optimized ROCm performance and attention defaults at launch on both platforms, including MIOpen tuning and per-package variables, experimental AOTriton attention, PyTorch allocator tuning, and per-package launch options. Legacy architectures instead force a math SDP fallback. The full variable list and exactly which ones are auto-applied are documented in [Environment Variables](environment-variables.md#amd-and-rocm-variables).
- ComfyUI offers optional extra commands for supported AMD GPUs. **Install ROCm Development SDK** is available on Windows and Linux; **Install Triton and SageAttention (ROCm)** (Sage Attention 1.x), **Install Flash Attention (ROCm)** (legacy architectures), and **Install bitsandbytes (ROCm)** (Python 3.12 environments) are available on Windows.
- **Packages:** ComfyUI, Stable Diffusion WebUI, Stable Diffusion WebUI Reforge, Stable Diffusion WebUI Forge - Neo, SD.Next, InvokeAI, SwarmUI, OneTrainer, Wan2GP, Fizgig and Omnichar Studio have ROCm support provided in Stability Matrix.

> [!NOTE]
> While not managed by Stability Matrix for ROCm installs, SD.Next installs its own ROCm SDK and torch when launched with the ROCm backend. On AMD systems it defaults to ROCm on both Windows and Linux, and ZLUDA remains an explicit Advanced Install choice. Its Windows ROCm path installs per-architecture packages from the official AMD ROCm repository, so support follows whatever architectures AMD publishes there; see the ROCm/TheRock GPU support table for the current list.

> [!NOTE]
> Forge Neo's upstream project officially supports NVIDIA CUDA only, so its ROCm support here is added by Stability Matrix and is not supported by the upstream developers.

**Caveats:**

- ROCm support in Stability Matrix is experimental on both Windows and Linux. While these package installations are generally in a working state, untested or edge-case issues and incompatibilities may appear. Most packages using Stability Matrix's ROCm installation print a notice at launch asking you to report issues to Stability Matrix first, since the setup may not be officially supported by the upstream package developers. Wan2GP relies on its package description disclaimer instead.
- Eligibility is based on the driver-reported `gfx` target. The pre-Vega and weak integrated GPUs listed above are treated as ROCm-incompatible up front and are not pre-selected for ROCm. Any other AMD GPU, including newer models, is accepted by the compatibility check and matched against the official AMD ROCm repository during installation. A newly released AMD GPU may work automatically once AMD publishes a matching device package there, without requiring a Stability Matrix update; if no matching device package is published, the install stops with a message naming the missing package. When the compatibility check fails, packages fall back to another supported backend or CPU. For SD.Next, an unsupported architecture fails its own ROCm installer instead of being routed to ZLUDA automatically. For a more detailed list of compatible AMD GPU architectures, refer to the ROCm/TheRock [GPU Support](https://github.com/ROCm/TheRock/blob/main/SUPPORTED_GPUS.md) page.
- ROCm still needs a compatible GPU driver. It is recommended to keep the Adrenalin or AMD PRO driver up to date on Windows and to keep the kernel and amdgpu driver up to date on Linux.
- System ROCm/HIP SDK variables (`ROCM_PATH`, `HIP_PATH`, and related paths) are neutralized in Stability Matrix-launched processes so a system install cannot shadow the venv build.

## AMD on Windows (ZLUDA and DirectML)

When native ROCm is not used on Windows, two fallback paths are available in certain WebUI packages: ZLUDA and DirectML. Native ROCm on Windows is strongly recommended over these paths when available, and Stability Matrix support for ZLUDA and DirectML issues is limited.

### ZLUDA

ZLUDA is a CUDA-to-AMD translation layer used by dedicated AMD-on-Windows packages. It is recommended on Windows AMD systems that are not covered by native ROCm.

- **Packages:** ComfyUI-Zluda, Stable Diffusion WebUI AMDGPU Forge, and SD.Next (manual Advanced Install choice only).
- **What Stability Matrix does automatically:**
  - For ComfyUI-Zluda and AMDGPU Forge, installs the ZLUDA runtime along with the required HIP SDK prerequisite (HIP SDK 6.4) and, for ComfyUI-Zluda, Visual Studio Build Tools for C++. Torch itself is installed from the CUDA index, since ZLUDA translates CUDA calls. SD.Next does not get a HIP SDK prerequisite from Stability Matrix; selecting ZLUDA there expects a system HIP SDK that the user installed separately.
  - ComfyUI-Zluda sets its own launch-time environment variables (`FLASH_ATTENTION_TRITON_AMD_ENABLE`, `MIOPEN_FIND_MODE`, `MIOPEN_LOG_LEVEL`, `ZLUDA_COMGR_LOG_LEVEL`, and a `TRITON_OVERRIDE_ARCH` derived from your GPU's `gfx` arch). See [Environment Variables](environment-variables.md#amd-and-rocm-variables) for details.
- **Caveats:**
  - Installing the HIP SDK and Build Tools may require administrator privileges and a reboot.
  - AMD GPUs below the RX 6800 may require additional manual setup (both ComfyUI-Zluda and AMDGPU Forge carry this disclaimer).
  - SD.Next's ZLUDA option relies on a system HIP SDK and is not provisioned by Stability Matrix.
  - ZLUDA is generally faster than DirectML for supported operations but remains an experimental translation layer.

### DirectML

> [!WARNING]
> DirectML is no longer in active development and has a high probability of bugs, compatibility problems, and poor performance. Use it only as a last resort.

DirectML is Microsoft's cross-vendor GPU acceleration API and acts as the broadest-compatibility fallback on Windows.

- **GPUs:** AMD, Intel, and some NVIDIA GPUs on Windows.
- **What Stability Matrix does automatically:** Installs the `torch-directml` package instead of a CUDA/ROCm torch build. On a Windows AMD system with no ROCm-supported GPU, DirectML/ZLUDA is the fallback recommendation.
- **Caveats:** Broad compatibility, but generally slower than CUDA or native ROCm. Where possible, prefer native ROCm or ZLUDA for AMD GPUs.
- **Packages:** ComfyUI, SD.Next, SwarmUI, SDFX, Stable Diffusion WebUI DirectML, and Fooocus-MRE list DirectML support.

## Intel (IPEX)

IPEX is the Intel Extension for PyTorch, targeting Intel's discrete and integrated Arc graphics via the XPU backend.

- **Platforms:** Windows and Linux.
- **GPUs:** Intel Arc graphics. Note that detection is name-based and matches GPUs whose name contains "Arc", so Arc A-series and B-series discrete cards and Core Ultra parts with integrated Arc graphics are the intended targets.
- **What Stability Matrix does automatically:**
  - Installs PyTorch from Intel's XPU index (`xpu`).
  - Recommends IPEX when an Intel Arc GPU is detected and the package supports it.
  - For SD.Next, the Intel path runs the package's own `--use-ipex` install/launch flow.
- **Caveats:** Because detection keys off the "Arc" name, older non-Arc Intel integrated graphics are not recognized as IPEX-capable.
- **Packages:** ComfyUI and SD.Next list IPEX support.

## Apple Silicon (MPS)

MPS is Apple's Metal Performance Shaders backend, used for GPU acceleration on Apple Silicon Macs.

- **Platform:** macOS on Apple Silicon (arm64). M1 and newer.
- **What Stability Matrix does automatically:**
  - On macOS ARM, hardware compatibility always passes during first-launch setup, so the MPS path is offered without a discrete GPU check.
  - MPS is included with PyTorch on macOS and needs no separate compute-library download; the torch install uses the CPU wheel index, and PyTorch provides the Metal-backed device at runtime.
- **Caveats:** Support is specific to Apple Silicon; Intel Macs are not covered by this path. As with any backend, individual model or node compatibility can still vary.
- **Packages:** ComfyUI, Stable Diffusion WebUI, SD.Next, Stable Diffusion WebUI Forge, InvokeAI, SwarmUI, SDFX, and Omnichar Studio list MPS support.

## CPU Fallback

CPU is the universal fallback that runs entirely on the processor with no GPU acceleration.

- **Platforms:** All.
- **What Stability Matrix does automatically:** Installs PyTorch from the CPU wheel index (`cpu`). When a package supports no backend that matches your detected hardware, the recommended default falls back to CPU.
- **Caveats:** CPU execution is dramatically slower than any GPU backend and is generally only suitable for testing, or for systems without a compatible GPU.
- **Packages:** Most inference WebUIs that support multiple backends include CPU (for example ComfyUI, Stable Diffusion WebUI, SD.Next, Stable Diffusion WebUI Forge, InvokeAI, SwarmUI, SDFX, and Fooocus-MRE).

## What's Next

- [Installing Packages](../package-manager/installing-packages.md) — Where the PyTorch backend is chosen during install
- [Environment Variables](environment-variables.md) — The full list of ROCm/HIP and PyTorch variables, and which ones Stability Matrix auto-applies
- [Supported Packages](../package-manager/supported-packages.md) — The full package list and their hardware badges
