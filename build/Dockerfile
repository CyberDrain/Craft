# ── Craft Runtime ──────────────────────────────────────────
# CyberDrain Runtime for Apps, Functions, Tasks.
#
# One shell-less Alpine (musl) image for both dev and production:
#   - dev builds pass --build-arg BUILD_CONFIGURATION=Debug (default: Release)
#   - no shell, no package manager, non-root (APP_UID=1654)
#   - no SSH server; layer one on downstream if a deployment needs it
# The SDK / build stage is Ubuntu (noble) publishing for linux-musl; the runtime is an Alpine root
# staged with `apk --root` into a scratch image, plus the .NET runtime from the aspnet alpine image.
#
# Default the base images to the GHCR mirror (CyberDrain/Containers) so builds survive an
# mcr.microsoft.com / Docker Hub outage. Build against upstream until the mirror carries the tags
# (dotnet/sdk:10.0-noble, dotnet/aspnet:10.0-alpine, library/alpine:3.24):
#   docker build -f build/Dockerfile --build-arg DOTNET_REGISTRY=mcr.microsoft.com \
#     --build-arg ALPINE_IMAGE=alpine:3.24 -t craft:local .
#
# Opt-in size trims (all default off; each removes things a typical Craft app never loads):
#   CRAFT_ADD_TYPE=false   no Roslyn/ref/, so no `Add-Type -TypeDefinition` (~33 MB)
#   PS_COMPAT_PRUNE=true   Windows-only / WCF / SQL client assemblies the PowerShell SDK drags in (~17 MB)
#   DOTNET_PRUNE=true      MVC, Razor, Blazor, SignalR, Identity, HttpSys; alt GCs, LTTng, debugger (~16 MB)
#   ICU_PRUNE=true         ICU data .NET never reads; every locale stays (~15 MB)
# A pruned assembly only fails when something loads it (FileNotFoundException at that call).
#
# ── Base image patching ──────────────────────────────────────────────────
# The tags below deliberately float on the `10.0-*` minor, so .NET runtime security patches are picked
# up automatically. That only works if the tag is actually re-resolved on each build:
#
#   docker build --pull -f build/Dockerfile -t craft:local .
#
# WITHOUT --pull, Docker reuses whatever `10.0-...` it already has locally, potentially for months. The
# CVEs this matters for live in /usr/share/dotnet/shared/Microsoft.NETCore.App/ — the shared runtime
# shipped by the base image, NOT anything referenced from Craft.csproj. No package bump can fix them
# and `dotnet list package --vulnerable` will never report them; only rebuilding on a newer base does.
# CI passes `pull: true` for the same reason (.github/workflows/*-container.yml).
#
# Do NOT pin these to an exact patch (e.g. 10.0.1) unless you also own the job that bumps the pin —
# a stale pin is strictly worse than a floating tag, because it looks deliberate.
ARG DOTNET_REGISTRY=ghcr.io/cyberdrain
ARG ALPINE_IMAGE=ghcr.io/cyberdrain/library/alpine:3.24

FROM ${DOTNET_REGISTRY}/dotnet/sdk:10.0-noble AS build
ARG BUILD_CONFIGURATION=Release
# false = no Roslyn/ref/, so no `Add-Type -TypeDefinition` (see Craft.csproj and the note above publish).
ARG CRAFT_ADD_TYPE=true
ARG PS_COMPAT_PRUNE=false
# Supplied automatically by buildx (amd64 / arm64). Mapped to a .NET RID below.
ARG TARGETARCH
WORKDIR /src

# Map the Docker arch to a .NET RID once, and reuse it for both restore and publish so the restore
# layer actually caches. A mismatch here silently costs a full re-restore on every publish.
RUN case "${TARGETARCH:-amd64}" in \
  amd64) echo linux-musl-x64   > /tmp/rid ;; \
  arm64) echo linux-musl-arm64 > /tmp/rid ;; \
  *) echo "unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
  esac

# Restore inputs only, so the restore layer caches across source-only changes. Directory.Build.props
# and global.json must land BEFORE restore: the props file sets properties restore evaluates, and
# global.json pins the SDK — omit either and restore and publish disagree about what they're building.
COPY Craft.csproj Directory.Build.props global.json ./
RUN dotnet restore -r "$(cat /tmp/rid)" -p:CraftAddType=${CRAFT_ADD_TYPE}

COPY . .
# Two things are load-bearing here:
#
#   Craft.csproj, named explicitly — with no argument `dotnet publish` resolves Craft.sln, which
#   includes tests/Craft.Tests and publishes xunit, testhost and coverlet into the runtime image.
#
#   -r <rid> --self-contained false — WITHOUT a RuntimeIdentifier, publish keeps the RID-agnostic
#   layout and copies EVERY platform's assets out of the NuGet packages: runtimes/win (17 MB), plus
#   osx, ios, tvos, solaris, illumos, freebsd and the other linux RIDs. That was 21 MB of a 53 MB
#   app layer, none of which a linux/amd64|arm64 image can ever load. Naming the RID makes the SDK
#   resolve one platform's assets and flatten them into the output root.
#   --self-contained false is explicit so this stays framework-dependent: the .NET runtime comes from
#   the base image, which is what lets a base-image refresh patch runtime CVEs (see the note above).
#
# ── DO NOT trim Roslyn or ref/ — `Add-Type -TypeDefinition` depends on BOTH ──────────────
# Runtime C# compilation is a capability a PowerShell host is expected to have, and hosted apps use
# it. It needs two things present, and removing either one breaks it:
#
#   Microsoft.CodeAnalysis.dll + Microsoft.CodeAnalysis.CSharp.dll   (~9 MB, the compiler)
#   ref/                                                             (~2 MB, reference assemblies)
#
# Both are tempting trim targets and both have been measured here. `Add-Type -TypeDefinition` run
# from inside a real CRAFT PowerShell runner:
#
#   ref/ deleted   -> FAIL: DirectoryNotFoundException: '/app/ref'   (compiler present but unusable)
#   ref/ present   -> OK:   compiled and invoked
#
# The failure mode is what makes this worth spelling out: it is not a build error, it surfaces as a
# runtime exception inside a hosted app's script, and dropping only the compiler produces a different
# exception for the same root problem. The satellite locale folders below ARE safe to delete; these
# two are not. To ship without them on purpose, build with --build-arg CRAFT_ADD_TYPE=false, which
# excludes both at restore so Craft.deps.json stays consistent; hosted code then needs precompiled DLLs.
RUN dotnet publish Craft.csproj -c ${BUILD_CONFIGURATION} -p:CraftAddType=${CRAFT_ADD_TYPE} \
  -r "$(cat /tmp/rid)" --self-contained false \
  -o /app/publish && \
  rm -f /app/publish/Craft.xml && \
  rm -rf \
  /app/publish/cs /app/publish/de /app/publish/es /app/publish/fr \
  /app/publish/it /app/publish/ja /app/publish/ko /app/publish/pl \
  /app/publish/pt-BR /app/publish/ru /app/publish/tr \
  /app/publish/zh-Hans /app/publish/zh-Hant && \
  if [ "$PS_COMPAT_PRUNE" = true ]; then cd /app/publish && rm -f \
  System.ServiceModel.*.dll System.Web.Services.Description.dll System.Data.SqlClient.dll \
  System.Data.Odbc.dll System.Data.OleDb.dll System.Drawing.Common.dll System.Private.Windows.*.dll \
  System.Speech.dll System.DirectoryServices.dll System.DirectoryServices.AccountManagement.dll \
  System.Management.dll System.Diagnostics.PerformanceCounter.dll System.Security.Cryptography.ProtectedData.dll \
  System.IO.Ports.dll libSystem.IO.Ports.Native.so System.ComponentModel.Composition*.dll; fi

# ── arm64 only: libpsl-native built for musl ──
# Microsoft.PowerShell.Native ships linux-musl-x64 but no linux-musl-arm64, so an arm64 publish falls back
# to the glibc linux-arm64 libpsl-native.so. Alpine cannot load it, every runspace open then fails, and
# startup stops before "HTTP ready". Build it from source here; amd64 keeps the packaged library.
FROM ${ALPINE_IMAGE} AS psl-native
ARG TARGETARCH
# PowerShell/PowerShell-Native v700.0.1
ARG PSL_NATIVE_COMMIT=0e619cee3591727a7beb1554b8e300fb790395d2
RUN mkdir /out && if [ "$TARGETARCH" = arm64 ]; then \
  apk add --no-cache build-base cmake \
  && wget -qO- "https://github.com/PowerShell/PowerShell-Native/archive/${PSL_NATIVE_COMMIT}.tar.gz" | tar xz -C /tmp \
  && cd "/tmp/PowerShell-Native-${PSL_NATIVE_COMMIT}/src/libpsl-native" \
  && cmake -DCMAKE_POLICY_VERSION_MINIMUM=3.5 . && make psl-native \
  && cp ../powershell-unix/libpsl-native.so /out/; fi

FROM ${DOTNET_REGISTRY}/dotnet/aspnet:10.0-alpine AS dotnet-src

# Shell-less Alpine root: apk installs only the .NET dependencies into /staging (no busybox, no
# apk-tools). The apk database stays so image scanners still see every package.
FROM ${ALPINE_IMAGE} AS runtime-root
ARG ICU_PRUNE=false
ARG DOTNET_PRUNE=false
COPY --from=dotnet-src /usr/share/dotnet /staging/usr/share/dotnet
RUN mkdir -p /staging/etc/apk && cp -r /etc/apk/keys /etc/apk/repositories /staging/etc/apk/ \
  && apk add --no-cache --root /staging --initdb alpine-baselayout-data alpine-release musl libgcc libstdc++ \
  libssl3 libcrypto3 ca-certificates-bundle icu-libs icu-data-full tzdata \
  && echo 'app:x:1654:1654::/home/app:/sbin/nologin' >> /staging/etc/passwd \
  && echo 'app:x:1654:' >> /staging/etc/group \
  && install -d -m 1777 /staging/tmp && install -d -m 0755 -o 1654 -g 1654 /staging/home/app \
  && mkdir -p /staging/usr/bin && ln -s /usr/share/dotnet/dotnet /staging/usr/bin/dotnet
# Break iterators, unit names, converters, transliteration, rule-based number formats and stringprep:
# .NET's globalization layer never calls them. icupkg names items after the output file, so the
# rewritten package must keep the original file name.
RUN if [ "$ICU_PRUNE" = true ]; then apk add --no-cache icu \
  && D=$(ls /staging/usr/share/icu/*/icudt*l.dat) \
  && icupkg -l "$D" | grep -E '^(brkitr|unit|rbnf|translit)/|\.cnv$|\.spp$|^(unames|cnvalias)\.icu$|^confusables\.cfu$' > /tmp/drop.txt \
  && mkdir /tmp/icu && icupkg -r /tmp/drop.txt "$D" "/tmp/icu/${D##*/}" && mv "/tmp/icu/${D##*/}" "$D"; fi
# The host does not check framework files against the framework's deps.json, so whole assemblies can
# go. Kept on purpose: libmscordaccore.so + createdump (crash dumps), IIS/HostFiltering (loaded by the
# web host defaults), WebSockets (dev frontend proxy).
RUN if [ "$DOTNET_PRUNE" = true ]; then cd /staging/usr/share/dotnet/shared \
  && rm -f Microsoft.NETCore.App/*/libclrgc.so Microsoft.NETCore.App/*/libclrgcexp.so \
  Microsoft.NETCore.App/*/libcoreclrtraceptprovider.so Microsoft.NETCore.App/*/libmscordbi.so \
  && cd Microsoft.AspNetCore.App/* && rm -f Microsoft.AspNetCore.Mvc*.dll Microsoft.AspNetCore.Razor*.dll \
  Microsoft.AspNetCore.Components*.dll Microsoft.AspNetCore.SignalR*.dll Microsoft.AspNetCore.Http.Connections*.dll \
  Microsoft.JSInterop.dll Microsoft.AspNetCore.Identity*.dll Microsoft.Extensions.Identity*.dll \
  Microsoft.AspNetCore.Server.HttpSys.dll Microsoft.AspNetCore.OutputCaching.dll Microsoft.AspNetCore.Session.dll \
  Microsoft.AspNetCore.ResponseCaching.dll Microsoft.AspNetCore.Rewrite.dll; fi

FROM scratch AS runtime
COPY --from=runtime-root /staging/ /
ENV APP_UID=1654 \
  DOTNET_RUNNING_IN_CONTAINER=true \
  PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
USER 1654
# IMPORTANT: the app lives in /app, NOT under /home. Azure App Service mounts persistent storage over
# /home when WEBSITES_ENABLE_APP_SERVICE_STORAGE=true, which shadows anything the image ships there —
# an app under /home/app loses its binaries at runtime ("Craft.dll does not exist"). So we keep the app
# in /app and make that dir writable by the non-root user via the chowned COPY below (no WORKDIR here —
# see that COPY for why).

# NOTE: the standalone /usr/share/powershell (~50 MB) is intentionally NOT copied.
# CRAFT hosts PowerShell in-process via Microsoft.PowerShell.SDK (engine + built-in
# modules ship in /app/publish). Restore these two lines only if a module spawns an
# external pwsh (Start-Job) or needs a $PSHOME-only module:
#   COPY --from=build /usr/share/powershell /usr/share/powershell
#   ENV PATH="/usr/share/powershell:${PATH}"

# Create /app owned by the non-root user. COPYing with NO preceding WORKDIR makes Docker CREATE the
# destination /app with this ownership; a `WORKDIR /app` first would pre-create it root-owned, leaving
# the directory node itself unwritable (only its contents chowned) — which is what blocked runtime
# _cache/_data creation. With this, the app user owns the whole /app tree. WORKDIR comes AFTER, when
# /app already exists app-owned.
COPY --chown=$APP_UID:$APP_UID --from=build /app/publish /app
# arm64: replaces the glibc libpsl-native.so from the publish; empty on amd64.
COPY --chown=$APP_UID:$APP_UID --from=psl-native /out/ /app/
WORKDIR /app

# ─── Runtime Configuration ────────────────────────────────
ARG APP_VERSION=0.0.0-local
ARG COMMIT_SHA=unknown
ARG IMAGE_TAG=latest
ENV APP_VERSION=$APP_VERSION
ENV COMMIT_SHA=$COMMIT_SHA
ENV IMAGE_TAG=$IMAGE_TAG
ENV CRAFT_VERSION=$APP_VERSION

ENV CRAFT_VERBOSE="false"

# Writable state needs no path envs: /app is app-owned (chowned COPY above), so runtime _cache/_data
# land there fine; logs + restart-tracker default to the app user's home (RuntimePaths in
# CraftSettings.cs). App-owned content such as API/Config/function-permissions.json is writable in
# place — downstream images that COPY additional files as root should still --chown them to APP_UID.

# ── Memory & runtime tuning ──
# musl's malloc, no mimalloc preload: lower peak RSS than mimalloc and the same throughput under
# the perf harness.
ENV POWERSHELL_TELEMETRY_OPTOUT=1
ENV POWERSHELL_UPDATECHECK=Off
# Skip the per-process Enter-PSHostProcess pipe (PS 7.6+); every runspace host creates one in /tmp.
ENV POWERSHELL_DIAGNOSTICS_OPTOUT=1
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1

# ── .NET GC tuning ──
ENV DOTNET_gcServer=0
ENV DOTNET_GCDynamicAdaptationMode=1
# Downstream images should set their own GC heap hard limit if needed.
#ENV DOTNET_GCHeapHardLimit=0x95E00000
ENV DOTNET_GCConserveMemory=7

# ── Thread pool ──
# An idle pool thread spins (default 70 iterations) before it sleeps. At the steady, moderate request rates a node
# serves, that spinning is a large share of all CPU: /healthz at 200 req/s on 8 cores went 0.47 -> 0.34 ms per request.
ENV DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=0

# App port only. Runs as the image's default non-root user (APP_UID=1654).
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080

# Exec form — no shell is invoked.
ENTRYPOINT ["dotnet", "Craft.dll"]
