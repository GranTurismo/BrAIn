FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /src
COPY BrainRelay.csproj .
RUN dotnet restore
COPY *.cs .
RUN dotnet publish -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine
WORKDIR /app
COPY --from=build /out .
ENV ASPNETCORE_URLS=http://0.0.0.0:8090 RELAY_PROXIED=1 DOTNET_gcServer=0 DOTNET_GCHeapHardLimit=0x10000000
EXPOSE 8090
USER app
ENTRYPOINT ["dotnet", "BrainRelay.dll"]
