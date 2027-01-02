# IKsCraftSyncLauncher

IKsCraftSyncLauncher is a Windows application for managing Minecraft Java Edition modpacks for a private multiplayer group. It helps a host prepare the server and client from one modpack and keeps players on the same pack version.

## v4.5.0 配信情報の署名とインストーラーの検証

**ホストと参加者の両方を v4.5.0 以降に更新してください。信頼できるホストにだけ接続してください。** ホストが選んだ MOD は参加者の PC でコードを実行できます。署名は MOD 自体の安全性を保証しません。

1. ホストは配信画面の「署名IDをコピー」を押し、本人確認ができる別の連絡手段で参加者に伝えます。
2. 参加者は接続先 URL を入力し、「署名IDを登録」で受け取った64桁の ID を貼り付け、接続先と ID を確認します。共有コードだけでは登録されません。
3. 通常どおりパックを選んで同期します。接続先ごとに初回登録が必要です。ホストの PC や Windows アカウントの変更などで ID が変わった場合は、理由と新しい ID を本人に確認してから再登録してください。

ホストの署名鍵は Windows のユーザーごとに生成し、DPAPI で保護します。署名IDは公開鍵の SHA-256 です。クライアントは要求ごとの乱数、パック名、manifest 本文に対する ECDSA P-256 署名を確認します。未登録、署名なし、不一致の場合は同期を中止します。通信失敗時の自動切替先も同じ ID の登録済み URL に限ります。

HTTP の通信内容は暗号化されません。パック一覧や診断ログなどは manifest 署名の対象外です。接続先を限定し、暗号化されたトンネルを併用してください。

新規取得する Java は Adoptium の配布情報にある SHA-256 と展開前に照合します。Forge・NeoForge・Fabric のインストーラーは、実行前に公式 Maven の SHA-512 と照合します。SHA-512 が HTTP 404 の場合のみ SHA-256 を使います。検証情報を取得できない場合や一致しない場合は導入を中止します。既存の Java は再検証しません。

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
