# IKsCraftSyncLauncher

IKsCraftSyncLauncher is a Windows application for managing Minecraft Java Edition modpacks for a private multiplayer group. It helps a host prepare the server and client from one modpack and keeps players on the same pack version.

## How it works

1. The host selects a modpack folder. The launcher reads mod metadata and checks Minecraft versions, loaders and dependencies.
2. The host reviews which mods belong on the client and server, then tests both configurations before approving distribution.
3. Players sync the approved pack and can browse a shared history of previously played mods by pack and version.

## CurseForge integration

The planned use of the CurseForge REST API includes identifying installed mods by file fingerprint, retrieving project information and finding compatible dependency releases. The launcher checks distribution permissions and file hashes before installing files obtained through the API.

This repository contains the project overview only. The application source, builds and mod files are private.

## 日本語

Minecraft Java Edition で友人と遊ぶための Windows 向けランチャーです。ホストはひとつのパックからサーバー用とクライアント用の構成を作成し、起動を確認してから配信できます。参加者は配信された構成を同期し、過去に遊んだ MOD をパック別・バージョン別に確認できます。

このリポジトリではプロジェクト概要のみを公開しています。
