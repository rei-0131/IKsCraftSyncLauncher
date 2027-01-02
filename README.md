# IKsCraftSyncLauncher

IKsCraftSyncLauncher is a Windows application for managing Minecraft Java Edition modpacks for a private multiplayer group. It helps a host prepare the server and client from one modpack and keeps players on the same pack version.

## v4.4.2

パックの起動準備時に、配信 URL のホスト名または IP をマルチプレイの「IKs」に登録します。既存の iks は更新し、他の登録は維持します。servers.dat は同期の対象外です。

v4.4 系では運用ツール、ワールド保管、MOD 構成の復元、更新署名、クラッシュの自動診断を追加しました。クラッシュ時は同じパックの latest.log も接続先ホストに送信します。ログに個人情報が残る場合があるため、信頼できるホストを指定してください。

Use IKsCraftSyncLauncher.exe as the fixed filename. For host-managed updates keep IKsCraftSyncLauncher.exe.sig beside the executable. Signing keys, webhook credentials and user settings are excluded from source control.

## v4.3.1

Update both host and client. Clients fetch verified JARs directly from supported providers or import matching local files. Diagnostic reports retain Minecraft and Windows usernames, UUIDs, XUIDs and client IDs. Review logs before sharing them.

## How it works

1. The host selects a modpack folder. The launcher reads mod metadata and checks Minecraft versions, loaders and dependencies.
2. The host reviews which mods belong on the client and server, then tests both configurations before approving distribution.
3. Players sync the approved pack and can browse a shared history of previously played mods by pack and version.

## CurseForge integration

The launcher uses the CurseForge REST API for identifying installed mods by file fingerprint, retrieving project information and finding compatible dependency releases. The launcher checks distribution permissions and file hashes before installing files obtained through the API.

This repository contains the Windows launcher source and smoke tests. It does not include builds, user settings or mod files.

## 日本語

v4.3.1 はホストとクライアントを両方更新してください。診断ログとホストへのエラー報告にはユーザー名、UUID、XUID、クライアント ID が残ります。

Minecraft Java Edition で友人と遊ぶための Windows 向けランチャーです。ホストはひとつのパックからサーバー用とクライアント用の構成を作成し、起動を確認してから配信できます。参加者は配信された構成を同期し、過去に遊んだ MOD をパック別・バージョン別に確認できます。

Windows 版のソースコードとテストを公開しています。利用者ごとの設定、実行ファイル、MOD 本体は含みません。

## Build and test

Use Windows with the .NET 10 SDK. Run the following commands from the repository root.

    dotnet build IKsCraftSyncLauncher.csproj -c Release
    dotnet run --project Tests/IKsCraftSyncLauncher.SmokeTests -c Release
    dotnet publish IKsCraftSyncLauncher.csproj -c Release -p:PublishProfile=FolderProfile

For pack construction, select your own server template folder containing server.properties. To enable optional CurseForge API lookups, set CURSEFORGE_API_KEY locally before starting the launcher. Keep credentials out of source control and shared logs.

パック構築時には server.properties を含むテンプレートフォルダを指定してください。CurseForge の追加検索を使う場合は、起動前に環境変数 CURSEFORGE_API_KEY を設定してください。
