FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY FormOCR.Core/FormOCR.Core.csproj FormOCR.Core/
COPY FormOCR.Api/FormOCR.Api.csproj FormOCR.Api/
RUN dotnet restore FormOCR.Api/FormOCR.Api.csproj

COPY FormOCR.Core/ FormOCR.Core/
COPY FormOCR.Api/ FormOCR.Api/
RUN dotnet publish FormOCR.Api/FormOCR.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends \
    libfontconfig1 libfreetype6 \
  && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish /app
RUN mkdir -p /app/data/keys /app/data/reports && ln -s /app/data/reports /app/reports

ENV ASPNETCORE_ENVIRONMENT=Production
ENV ConnectionStrings__Default="Data Source=/app/data/formocr.db"
ENV DataProtection__KeysPath="/app/data/keys"
ENV ASPNETCORE_URLS="http://0.0.0.0:5015"
EXPOSE 5015

ENTRYPOINT ["dotnet", "/app/FormOCR.Api.dll"]
