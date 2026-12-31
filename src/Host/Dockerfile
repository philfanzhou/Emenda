ARG ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0
ARG APP_VERSION=0.0.0-dev
ARG APP_REVISION=
ARG APP_CHANNEL=development

FROM ${ASPNET_IMAGE} AS base
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends tesseract-ocr tesseract-ocr-osd libfontconfig1 fonts-noto-cjk fonts-dejavu-core && rm -rf /var/lib/apt/lists/*
EXPOSE 5007

FROM --platform=$BUILDPLATFORM ${SDK_IMAGE} AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY src/Database/Emenda.Database.csproj src/Database/
COPY src/Domain/Emenda.Domain.csproj src/Domain/
COPY src/Service/Emenda.Service.csproj src/Service/
COPY src/Host/Emenda.Host.csproj src/Host/
COPY vendor/Emenda.Common/Emenda.Common.csproj vendor/Emenda.Common/

RUN dotnet restore "src/Host/Emenda.Host.csproj"

COPY src src
COPY docs/Integration/mistake-http-v1.json docs/Integration/mistake-http-v1.json
COPY docs/Integration/mistake-http-v2.json docs/Integration/mistake-http-v2.json
COPY docs/Integration/mistake-http-v3.json docs/Integration/mistake-http-v3.json
COPY docs/Integration/mistake-http-v4.json docs/Integration/mistake-http-v4.json
COPY docs/Integration/mistake-http-v5.json docs/Integration/mistake-http-v5.json
COPY docs/Integration/mistake-http-v6.json docs/Integration/mistake-http-v6.json
COPY docs/Integration/mistake-http-v7.json docs/Integration/mistake-http-v7.json
COPY docs/Integration/mistake-http-v8.json docs/Integration/mistake-http-v8.json
COPY docs/Integration/mistake-http-v9.json docs/Integration/mistake-http-v9.json
COPY docs/Integration/mistake-http-v10.json docs/Integration/mistake-http-v10.json
COPY docs/Integration/mistake-http-v11.json docs/Integration/mistake-http-v11.json
COPY docs/Integration/mistake-http-v12.json docs/Integration/mistake-http-v12.json
COPY docs/Integration/mistake-http-v13.json docs/Integration/mistake-http-v13.json
COPY docs/Integration/mistake-http-v14.json docs/Integration/mistake-http-v14.json
COPY docs/Integration/mistake-http-v15.json docs/Integration/mistake-http-v15.json
COPY docs/Integration/mistake-http-v16.json docs/Integration/mistake-http-v16.json
COPY docs/Integration/emenda-intake-v1.json docs/Integration/emenda-intake-v1.json
COPY docs/Integration/emenda-extraction-v1.json docs/Integration/emenda-extraction-v1.json
COPY docs/Integration/emenda-extraction-v2.json docs/Integration/emenda-extraction-v2.json
COPY docs/Integration/emenda-extraction-v3.json docs/Integration/emenda-extraction-v3.json
COPY docs/Integration/emenda-extraction-v4.json docs/Integration/emenda-extraction-v4.json
COPY docs/Integration/emenda-extraction-v5.json docs/Integration/emenda-extraction-v5.json
COPY docs/Integration/emenda-extraction-v6.json docs/Integration/emenda-extraction-v6.json
COPY docs/Integration/emenda-extraction-v7.json docs/Integration/emenda-extraction-v7.json
COPY docs/Integration/emenda-extraction-v8.json docs/Integration/emenda-extraction-v8.json
COPY docs/Integration/emenda-extraction-v9.json docs/Integration/emenda-extraction-v9.json
COPY docs/Integration/emenda-extraction-v10.json docs/Integration/emenda-extraction-v10.json
COPY docs/Integration/emenda-extraction-v11.json docs/Integration/emenda-extraction-v11.json
COPY docs/Integration/emenda-extraction-v12.json docs/Integration/emenda-extraction-v12.json
COPY docs/Integration/emenda-extraction-v13.json docs/Integration/emenda-extraction-v13.json
COPY docs/Integration/emenda-extraction-v14.json docs/Integration/emenda-extraction-v14.json
COPY docs/Integration/emenda-extraction-v15.json docs/Integration/emenda-extraction-v15.json
COPY docs/Integration/emenda-extraction-v16.json docs/Integration/emenda-extraction-v16.json
COPY docs/Integration/emenda-extraction-v17.json docs/Integration/emenda-extraction-v17.json
COPY docs/Integration/emenda-extraction-v18.json docs/Integration/emenda-extraction-v18.json
COPY docs/Integration/emenda-extraction-v19.json docs/Integration/emenda-extraction-v19.json
COPY docs/Integration/emenda-extraction-v20.json docs/Integration/emenda-extraction-v20.json
COPY docs/Integration/emenda-extraction-v21.json docs/Integration/emenda-extraction-v21.json
COPY docs/Integration/emenda-extraction-v22.json docs/Integration/emenda-extraction-v22.json
COPY docs/Integration/emenda-extraction-v23.json docs/Integration/emenda-extraction-v23.json
COPY docs/Integration/emenda-extraction-v24.json docs/Integration/emenda-extraction-v24.json
COPY docs/Integration/emenda-extraction-v25.json docs/Integration/emenda-extraction-v25.json
COPY docs/Integration/emenda-extraction-v26.json docs/Integration/emenda-extraction-v26.json
COPY docs/Integration/emenda-extraction-v27.json docs/Integration/emenda-extraction-v27.json
COPY docs/Integration/emenda-extraction-v28.json docs/Integration/emenda-extraction-v28.json
COPY vendor/Emenda.Common vendor/Emenda.Common

RUN dotnet publish "src/Host/Emenda.Host.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false --no-restore

FROM base AS final
WORKDIR /app
ARG APP_VERSION
ARG APP_REVISION
ARG APP_CHANNEL
LABEL org.opencontainers.image.title="Emenda" \
      org.opencontainers.image.description="Self-hosted AI-driven mistake management service for learning platforms" \
      org.opencontainers.image.source="https://github.com/philfanzhou/Emenda" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version="${APP_VERSION}" \
      org.opencontainers.image.revision="${APP_REVISION}" \
      org.opencontainers.image.channel="${APP_CHANNEL}"
ENV APP_VERSION=${APP_VERSION}
ENV APP_REVISION=${APP_REVISION}
ENV APP_CHANNEL=${APP_CHANNEL}
# Legacy caller import mount. PostgreSQL owns all subsequent changes.
RUN mkdir -p /app/data
ENV Emenda__Security__DynamicCallers__Path=/app/data/emenda-callers.json
VOLUME /app/data
COPY --from=build /app/publish .

ENTRYPOINT ["dotnet", "Emenda.Host.dll"]
