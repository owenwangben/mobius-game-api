# ---- 編譯階段：完整 SDK ----
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src

# 先只複製專案檔並還原套件：程式碼改動時，這一層可以沿用快取
COPY src/MobiusGame.Api/MobiusGame.Api.csproj src/MobiusGame.Api/
RUN dotnet restore src/MobiusGame.Api/MobiusGame.Api.csproj

COPY src/ src/
RUN dotnet publish src/MobiusGame.Api/MobiusGame.Api.csproj \
    -c Release -o /app/publish --no-restore

# ---- 執行階段：只有執行環境，映像檔較小 ----
FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .

# 用映像檔內建的非 root 使用者執行
USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "MobiusGame.Api.dll"]
