# Containerized build for beacon-widget (see README.md "Widget side" and
# "Design decisions"). Produces a self-contained, single-file win-x64
# publish -- the .NET 8 SDK lives only inside this image, and the produced
# exe bundles its own .NET runtime, so neither the SDK nor the Desktop
# Runtime needs to be installed on the machine doing the build or the
# machine running the exe. See README.md "Manual testing" for the expected
# build + launch + single-instance-guard verification steps.
#
# EnableWindowsTargeting=true is what lets the Linux-based SDK image
# cross-compile a net8.0-windows WPF project at all (WPF's build targets
# normally refuse to load outside Windows).
#
# PublishSingleFile + IncludeNativeLibrariesForSelfExtract collapse the
# ~190-file self-contained output down to one beacon-widget.exe (native
# libs self-extract to a temp dir at startup; this is normal single-file
# behavior and was verified to launch cleanly).
#
# Not used to *run* the app (WPF needs a real Windows display); only to
# build it. See build-widget.sh at the repo root for the one-command
# build -> extract-artifact flow.
FROM mcr.microsoft.com/dotnet/sdk:8.0

WORKDIR /src
COPY . .

RUN dotnet publish beacon-widget.csproj \
      -c Release \
      -r win-x64 \
      --self-contained true \
      -p:EnableWindowsTargeting=true \
      -p:PublishSingleFile=true \
      -p:IncludeNativeLibrariesForSelfExtract=true \
      -o /out
