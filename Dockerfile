# syntax=docker/dockerfile:1

# ── 1) Frontend: Vue 3 + Vite ───────────────────────────────────────
# Builder stages run on the native build arch ($BUILDPLATFORM): the outputs
# (static JS, framework-dependent .NET IL) are architecture-independent, so
# only the runtime stage is resolved per target platform — no QEMU needed.
FROM --platform=$BUILDPLATFORM node:22-alpine AS frontend
WORKDIR /fe
COPY frontend/package.json frontend/package-lock.json ./
RUN npm ci
COPY frontend/ ./
# vite.config.ts emits the built SPA into ../backend/NarwalServer/wwwroot
RUN npm run build

# ── 2) Backend: .NET 10 publish (SPA copied in as wwwroot) ─────────
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS backend
WORKDIR /src
COPY backend/NarwalServer/ ./
COPY --from=frontend /backend/NarwalServer/wwwroot ./wwwroot
RUN dotnet publish -c Release -o /publish

# ── 3) Runtime ──────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=backend /publish ./
EXPOSE 5080
VOLUME ["/app/data"]
ENTRYPOINT ["dotnet", "NarwalServer.dll"]
