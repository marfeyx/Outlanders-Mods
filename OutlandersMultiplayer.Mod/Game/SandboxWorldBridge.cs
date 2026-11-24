using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using HarmonyLib;
using OutlandersMultiplayer.Core.Snapshots;

namespace OutlandersMultiplayer.Mod.Game;

public sealed class SandboxWorldBridge
{
    private const string CloudHarmonyId = "marfeyx.outlanders-multiplayer.guest-saves";
    private static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(75);
    private static readonly string[] SlotSuffixes = { "", ".meta", ".backup", ".meta.backup" };
    private static SandboxWorldBridge? _isolatingBridge;
    private readonly Action<string> _log;
    private readonly List<GuestSlot> _guestSlots = new();
    private Binding? _api;
    private Action? _pending;
    private PendingLoad? _load;
    private GuestSlot? _nativeGuestLoad;
    private bool _leaveRequested;
    private long _leaveAfter;
    private bool _reportedCleanupFailure;

    public SandboxWorldBridge(Action<string> log) => _log = log;

    public int? WorldIdentity
    {
        get
        {
            try { return TryBind()?.ReadSandbox(BoundGuestSlot()?.Level)?.Identity; }
            catch (Exception) { return null; }
        }
    }

    public bool IsSandboxReady => WorldIdentity.HasValue;

    public void Capture(Action<byte[]> onReady, Action<string> onError)
    {
        Schedule(() =>
        {
            byte[] bytes;
            try
            {
                var api = TryBind() ?? throw new InvalidOperationException("Outlanders is still starting.");
                var guestSlot = BoundGuestSlot();
                var world = api.ReadSandbox(guestSlot?.Level) ?? throw new InvalidOperationException("Open a Sandbox world to host it.");
                var path = guestSlot?.Path ?? api.GetSavePath(world.Level);
                var savedBeforeCapture = File.GetLastWriteTimeUtc(path);
                api.SaveMap.Invoke(world.Game, null);
                if (File.GetLastWriteTimeUtc(path) == savedBeforeCapture)
                    throw new IOException("Outlanders did not write a fresh copy of the active world.");
                var length = new FileInfo(path).Length;
                if (length <= 0 || length > SnapshotLimits.MaxUncompressedBytes)
                    throw new InvalidDataException("The Sandbox save is empty or exceeds the multiplayer size limit.");
                bytes = File.ReadAllBytes(path);
                _log($"Captured current Sandbox slot {Path.GetFileName(path)} ({bytes.Length} bytes).");
            }
            catch (Exception error)
            {
                onError("Couldn't capture the open Sandbox. " + OutlandersGameApi.ErrorMessage(error));
                return;
            }
            onReady(bytes);
        }, onError);
    }

    public void Load(byte[] snapshot, Action onReady, Action<string> onError, bool preserveView = false)
    {
        Schedule(() =>
        {
            try
            {
                var api = TryBind() ?? throw new InvalidOperationException("Outlanders is still starting.");
                var game = OutlandersGameApi.Singleton(api.GameType)
                    ?? throw new InvalidOperationException("Wait for the Outlanders main menu before joining.");
                if (api.Loading.GetValue(game) is true)
                    throw new InvalidOperationException("Wait for Outlanders to finish loading, then join again.");
                EnsureGuestIsolation(api);
                var priorWorld = api.ReadSandbox(BoundGuestSlot()?.Level);
                var camera = preserveView && priorWorld != null ? TryReadCamera(api) : null;
                ProfileBookmark? bookmark = null;
                if (priorWorld != null)
                {
                    var priorSavePath = api.GetSavePath(priorWorld.Level);
                    bookmark = _guestSlots.Find(slot => StringComparer.OrdinalIgnoreCase.Equals(priorSavePath, slot.Path))?.Profile;
                    if (bookmark == null)
                        api.SaveMap.Invoke(game, null);
                }
                var slot = RegisterSnapshot(api, snapshot, bookmark ?? api.BookmarkProfile());
                var minimal = api.LoadMinimal.Invoke(null, new object[] { slot.Path })
                    ?? throw new InvalidDataException("Outlanders could not read the shared Sandbox save.");
                if (api.IsSane.Invoke(minimal, null) is not true)
                    throw new InvalidDataException("The shared Sandbox save is invalid.");
                var endless = api.GetEndlessData.Invoke(minimal, null)
                    ?? throw new InvalidDataException("The shared save has no Sandbox settings.");
                _load = new PendingLoad(slot, priorWorld?.Identity, Stopwatch.StartNew(), camera, onReady, onError);
                _nativeGuestLoad = slot;
                api.ContinueGuestLevel(game, endless, slot.Level);
                _log($"Opening multiplayer Sandbox copy {Path.GetFileName(slot.Path)}.");
            }
            catch (Exception error)
            {
                _load = null;
                _nativeGuestLoad = null;
                onError("Couldn't open the shared Sandbox. " + OutlandersGameApi.ErrorMessage(error));
            }
        }, onError);
    }

    public void Update()
    {
        var pending = _pending;
        _pending = null;
        pending?.Invoke();

        if (_load is { } load)
        {
            Sandbox? world = null;
            string? error = null;
            try { world = load.Slot.MapRequested ? _api?.ReadSandbox(load.Slot.Level) : null; }
            catch (Exception failure) { error = OutlandersGameApi.ErrorMessage(failure); }

            if (world is { } loaded && loaded.Level == load.Slot.Level && loaded.Identity != load.PriorIdentity)
            {
                load.Slot.WorldIdentity = loaded.Identity;
                _api!.CurrentLevel.SetValue(loaded.Game, loaded.Level);
                _load = null;
                _nativeGuestLoad = null;
                if (load.Camera != null) TryRestoreCamera(load.Camera);
                _log($"Opened multiplayer Sandbox copy {Path.GetFileName(load.Slot.Path)}.");
                load.OnReady();
            }
            else if (load.Elapsed.Elapsed >= LoadTimeout)
            {
                _load = null;
                _nativeGuestLoad = null;
                load.OnError(error ?? "Outlanders took too long to open the shared Sandbox.");
            }
        }

        if (_guestSlots.Count != 0) RemoveUnusedGuestSlots();
        if (_leaveRequested && Stopwatch.GetTimestamp() >= _leaveAfter) ReturnGuestToMenu();
    }

    public void Reset()
    {
        _pending = null;
        _load = null;
    }

    public void Leave()
    {
        Reset();
        _leaveRequested = _guestSlots.Count != 0;
        _leaveAfter = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4;
    }

    private void ReturnGuestToMenu()
    {
        if (_api == null)
        {
            _leaveRequested = false;
            return;
        }

        try
        {
            var game = OutlandersGameApi.Singleton(_api.GameType);
            if (game == null || _api.Loading.GetValue(game) is true) return;
            _leaveRequested = false;
            var candidate = BoundGuestSlot() ?? _nativeGuestLoad;
            if (candidate != null && _api.ReadSandbox(candidate.Level) is { } world)
            {
                candidate.WorldIdentity = world.Identity;
                _api.ReturnToMenu(game);
                _log("Returning guest Sandbox to the main menu.");
            }
            _nativeGuestLoad = null;
        }
        catch (Exception error)
        {
            _leaveRequested = false;
            _log("Could not leave the guest Sandbox. " + OutlandersGameApi.ErrorMessage(error));
        }
    }

    private void Schedule(Action operation, Action<string> onError)
    {
        if (_pending != null || _load != null)
        {
            onError("A Sandbox operation is already in progress.");
            return;
        }
        _pending = operation;
    }

    private Binding? TryBind()
    {
        if (_api != null) return _api;
        var game = OutlandersGameApi.GameAssembly;
        return game == null ? null : _api = new Binding(game);
    }

    private GuestSlot RegisterSnapshot(Binding api, byte[] snapshot, ProfileBookmark profile)
    {
        if (snapshot.Length == 0 || snapshot.Length > SnapshotLimits.MaxUncompressedBytes)
            throw new InvalidDataException("The shared Sandbox save has an invalid size.");

        for (var index = 0; index < 10000; index++)
        {
            var level = (int)api.EndlessIndex.Invoke(null, new object[] { index })!;
            var path = api.GetSavePath(level);
            var folder = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(folder);
            using (var existing = Directory.EnumerateFiles(folder, Path.GetFileName(path) + "*").GetEnumerator())
            {
                if (existing.MoveNext()) continue;
            }

            var temporary = path + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temporary, snapshot);
                File.Move(temporary, path);
            }
            catch (IOException) when (File.Exists(path))
            {
                continue;
            }
            finally
            {
                File.Delete(temporary);
            }

            var slot = new GuestSlot(level, path, profile);
            _guestSlots.Add(slot);
            return slot;
        }
        throw new IOException("No Sandbox slot is available for the temporary multiplayer copy.");
    }

    private void RemoveUnusedGuestSlots()
    {
        if (_api == null) return;
        try
        {
            var game = OutlandersGameApi.Singleton(_api.GameType);
            if (game == null) return;
            var identity = _api.GetWorldIdentity();
            var level = (int)_api.CurrentLevel.GetValue(game)!;
            var menuVisible = _api.IsMainMenuVisible();

            foreach (var slot in _guestSlots.ToArray())
            {
                if (ReferenceEquals(slot, _nativeGuestLoad) || (identity.HasValue && !menuVisible &&
                    (slot.WorldIdentity == identity || (slot.WorldIdentity == null && slot.Level == level))))
                    continue;

                _api.RestoreProfile(slot.Profile, slot.Level);
                foreach (var suffix in SlotSuffixes) File.Delete(slot.Path + suffix);
                _guestSlots.Remove(slot);
                _log($"Removed temporary Sandbox copy {Path.GetFileName(slot.Path)}.");
            }
            _reportedCleanupFailure = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TargetInvocationException)
        {
            if (_reportedCleanupFailure) return;
            _reportedCleanupFailure = true;
            _log("Could not remove the temporary Sandbox copy. " + OutlandersGameApi.ErrorMessage(error));
        }
    }

    private void EnsureGuestIsolation(Binding api)
    {
        if (_isolatingBridge == this) return;
        var harmony = new HarmonyLib.Harmony(CloudHarmonyId);
        var game = api.GameType.Assembly;
        var services = OutlandersGameApi.RequireType(game, "GameServices");
        var saves = OutlandersGameApi.RequireType(game, "SaveManager");
        var @static = OutlandersGameApi.Static;
        try
        {
            Patch(OutlandersGameApi.RequireMethod(saves, "LoadMap", @static, typeof(int)), nameof(LoadGuestMapPrefix));
            Patch(OutlandersGameApi.RequireMethod(saves, "SaveMap", @static, typeof(int),
                OutlandersGameApi.RequireType(game, "MapSave"), typeof(long)), nameof(SaveGuestMapPrefix));
            Patch(OutlandersGameApi.RequireMethod(services, "UploadLocalSaveGameToCloud", @static, typeof(string)),
                nameof(UploadProfilePrefix));
            Patch(OutlandersGameApi.RequireMethod(services, "UploadLevelToCloud", @static, typeof(int), typeof(string)),
                nameof(UploadLevelPrefix));
            _isolatingBridge = this;
        }
        catch
        {
            harmony.UnpatchSelf();
            throw;
        }

        void Patch(MethodInfo target, string prefix)
        {
            var method = typeof(SandboxWorldBridge).GetMethod(prefix, @static)!;
            harmony.Patch(target, prefix: new HarmonyMethod(method));
        }
    }

    private GuestSlot? BoundGuestSlot()
    {
        if (_guestSlots.Count == 0 || _api == null) return null;
        try
        {
            return _api.GetWorldIdentity() is int identity
                ? _guestSlots.Find(slot => slot.WorldIdentity == identity)
                : null;
        }
        catch (TargetInvocationException)
        {
            return null;
        }
    }

    private static void LoadGuestMapPrefix(ref int __0)
    {
        var bridge = _isolatingBridge;
        if (bridge?._nativeGuestLoad is not { } slot || bridge._api is not { } api) return;
        slot.MapRequested = true;
        if (OutlandersGameApi.Singleton(api.GameType) is { } game && api.CurrentLevel.GetValue(game) is int current &&
            current != slot.Level)
            api.CurrentLevel.SetValue(game, slot.Level);
        __0 = slot.Level;
    }

    private static void SaveGuestMapPrefix(ref int __0)
    {
        var bridge = _isolatingBridge;
        var guest = bridge?._nativeGuestLoad is { MapRequested: true } pending ? pending : bridge?.BoundGuestSlot();
        if (guest != null) __0 = guest.Level;
    }

    private bool GuestSlotIsActive() => _nativeGuestLoad != null || BoundGuestSlot() != null;

    private static bool UploadProfilePrefix() => _isolatingBridge?.GuestSlotIsActive() != true;

    private static bool UploadLevelPrefix(int __0, string __1) => _isolatingBridge?.GuestSlotIsActive() != true &&
        _isolatingBridge?._guestSlots.Exists(slot => slot.Level == __0 &&
            StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(slot.Path), Path.GetFileName(__1))) != true;

    private object? TryReadCamera(Binding api)
    {
        try
        {
            var type = OutlandersGameApi.RequireType(api.GameType.Assembly, "CameraSaveData");
            var camera = Activator.CreateInstance(type);
            if (camera != null)
                OutlandersGameApi.RequireMethod(type, "ReadData", OutlandersGameApi.Instance).Invoke(camera, null);
            return camera;
        }
        catch (Exception error)
        {
            _log("Could not preserve the Sandbox camera. " + OutlandersGameApi.ErrorMessage(error));
            return null;
        }
    }

    private void TryRestoreCamera(object camera)
    {
        try
        {
            var type = camera.GetType();
            if (OutlandersGameApi.RequireMethod(type, "SafePosition", OutlandersGameApi.Instance).Invoke(camera, null) is true)
                OutlandersGameApi.RequireMethod(type, "ApplyData", OutlandersGameApi.Instance).Invoke(camera, null);
        }
        catch (Exception error)
        {
            _log("Could not restore the Sandbox camera. " + OutlandersGameApi.ErrorMessage(error));
        }
    }

    private sealed record ProfileBookmark(string Id, int LastPlayed, int LastSandboxPlayed);
    private sealed record GuestSlot(int Level, string Path, ProfileBookmark Profile)
    {
        internal int? WorldIdentity { get; set; }
        internal bool MapRequested { get; set; }
    }
    private sealed record PendingLoad(GuestSlot Slot, int? PriorIdentity, Stopwatch Elapsed, object? Camera,
        Action OnReady, Action<string> OnError);
    private sealed record Sandbox(object Game, int Level, int Identity);

    private sealed class Binding
    {
        private readonly Type _worldType;
        private readonly Type? _mainMenuType;
        private readonly PropertyInfo _initialized;
        private readonly PropertyInfo _worldIsEndless;
        private readonly MethodInfo _instanceId;
        private readonly MethodInfo _isUnityObjectAlive;
        private readonly MethodInfo _levelFileName;
        private readonly PropertyInfo _saveGameCurrent;
        private readonly PropertyInfo _saveGameId;
        private readonly MethodInfo _writeLocalProfile;
        private readonly PropertyInfo _lastPlayed;
        private readonly PropertyInfo _lastSandboxPlayed;
        private readonly PropertyInfo _endlessData;
        private readonly MethodInfo _continueLevel;
        private readonly MethodInfo _loadMainMenu;
        private readonly PropertyInfo _mapViewManager;
        private readonly MethodInfo _disableMapViews;

        internal Binding(Assembly gameAssembly)
        {
            var instance = OutlandersGameApi.Instance;
            var @static = OutlandersGameApi.Static;
            GameType = OutlandersGameApi.RequireType(gameAssembly, "Game");
            _worldType = OutlandersGameApi.RequireType(gameAssembly, "WorldBehaviour");
            _mainMenuType = gameAssembly.GetType("Il2CppBigScreenUI.MainMenu");
            var saves = OutlandersGameApi.RequireType(gameAssembly, "SaveManager");
            var saveGame = OutlandersGameApi.RequireType(gameAssembly, "SaveGame");
            var minimal = OutlandersGameApi.RequireType(gameAssembly, "MapSaveMinimal");
            CurrentLevel = OutlandersGameApi.RequireProperty(GameType, "CurrentLevel", instance);
            _endlessData = OutlandersGameApi.RequireProperty(GameType, "EndlessData", instance);
            Loading = OutlandersGameApi.RequireProperty(GameType, "loading", instance);
            _initialized = OutlandersGameApi.RequireProperty(_worldType, "InitializeComplete", instance);
            _worldIsEndless = OutlandersGameApi.RequireProperty(_worldType, "Endless", @static);
            _instanceId = OutlandersGameApi.RequireMethod(_worldType, "GetInstanceID", instance);
            var unityObject = _instanceId.DeclaringType!;
            _isUnityObjectAlive = OutlandersGameApi.RequireMethod(unityObject, "op_Implicit", @static, unityObject);
            _saveGameCurrent = OutlandersGameApi.RequireProperty(saves, "Current", @static);
            _saveGameId = OutlandersGameApi.RequireProperty(saves, "SaveGameID", @static);
            _writeLocalProfile = OutlandersGameApi.RequireMethod(saves, "SaveGame", @static, saveGame, typeof(string));
            _lastPlayed = OutlandersGameApi.RequireProperty(saveGame, "lastPlayed", instance);
            _lastSandboxPlayed = OutlandersGameApi.RequireProperty(saveGame, "LastSandboxPlayed", instance);
            _levelFileName = OutlandersGameApi.RequireMethod(saves, "LevelFileName", @static, typeof(int));
            LoadMinimal = OutlandersGameApi.RequireMethod(saves, "LoadMapMinimal", @static, typeof(string));
            EndlessIndex = OutlandersGameApi.RequireMethod(saves, "EndlessIndex", @static, typeof(int));
            GetEndlessData = OutlandersGameApi.RequireMethod(minimal, "GetEndlessData", instance);
            IsSane = OutlandersGameApi.RequireMethod(minimal, "IsSane", instance);
            _continueLevel = OutlandersGameApi.RequireMethod(GameType, "ContinueLevel", instance, typeof(int));
            _loadMainMenu = OutlandersGameApi.RequireMethod(GameType, "LoadMainMenu", instance);
            _mapViewManager = OutlandersGameApi.RequireProperty(_worldType, "MapViewManager", instance);
            _disableMapViews = OutlandersGameApi.RequireMethod(_mapViewManager.PropertyType, "DisableAllViews", instance);
            SaveMap = OutlandersGameApi.RequireMethod(GameType, "SaveMap", instance);
        }

        internal Type GameType { get; }
        internal PropertyInfo CurrentLevel { get; }
        internal PropertyInfo Loading { get; }
        internal MethodInfo LoadMinimal { get; }
        internal MethodInfo EndlessIndex { get; }
        internal MethodInfo GetEndlessData { get; }
        internal MethodInfo IsSane { get; }
        internal MethodInfo SaveMap { get; }

        internal int? GetWorldIdentity()
        {
            var world = OutlandersGameApi.Singleton(_worldType);
            return world != null && _isUnityObjectAlive.Invoke(null, new[] { world }) is true
                ? (int?)_instanceId.Invoke(world, null)
                : null;
        }

        internal bool IsMainMenuVisible()
        {
            if (_mainMenuType == null || OutlandersGameApi.Singleton(_mainMenuType) is not { } menu ||
                _isUnityObjectAlive.Invoke(null, new[] { menu }) is not true)
                return false;
            var gameObject = _mainMenuType.GetProperty("gameObject", OutlandersGameApi.Instance)?.GetValue(menu);
            return gameObject?.GetType().GetProperty("activeInHierarchy")?.GetValue(gameObject) is true;
        }

        internal void ReturnToMenu(object game)
        {
            var world = OutlandersGameApi.Singleton(_worldType);
            var mapView = world == null ? null : _mapViewManager.GetValue(world);
            _loadMainMenu.Invoke(game, null);
            if (mapView != null) _disableMapViews.Invoke(mapView, null);
        }

        internal void ContinueGuestLevel(object game, object endless, int level)
        {
            var priorEndlessData = _endlessData.GetValue(game);
            _endlessData.SetValue(game, endless);
            try
            {
                _continueLevel.Invoke(game, new object[] { level });
            }
            catch
            {
                _endlessData.SetValue(game, priorEndlessData);
                throw;
            }
        }

        internal ProfileBookmark BookmarkProfile()
        {
            var profile = _saveGameCurrent.GetValue(null)
                ?? throw new InvalidOperationException("Outlanders has no active save profile.");
            var id = _saveGameId.GetValue(null) as string
                ?? throw new InvalidOperationException("Outlanders has no active save profile ID.");
            return new ProfileBookmark(id, (int)_lastPlayed.GetValue(profile)!, (int)_lastSandboxPlayed.GetValue(profile)!);
        }

        internal void RestoreProfile(ProfileBookmark bookmark, int guestLevel)
        {
            if (!StringComparer.Ordinal.Equals(_saveGameId.GetValue(null) as string, bookmark.Id) ||
                _saveGameCurrent.GetValue(null) is not { } profile)
                return;
            var played = _lastPlayed.GetValue(profile) is int lastPlayed && lastPlayed == guestLevel;
            var sandbox = _lastSandboxPlayed.GetValue(profile) is int lastSandboxPlayed && lastSandboxPlayed == guestLevel;
            if (played) _lastPlayed.SetValue(profile, bookmark.LastPlayed);
            if (sandbox) _lastSandboxPlayed.SetValue(profile, bookmark.LastSandboxPlayed);
            if (played || sandbox) _writeLocalProfile.Invoke(null, new[] { profile, bookmark.Id });
        }

        internal Sandbox? ReadSandbox(int? expectedLevel = null)
        {
            var game = OutlandersGameApi.Singleton(GameType);
            if (game == null || Loading.GetValue(game) is not false)
                return null;
            var level = expectedLevel ?? (int)CurrentLevel.GetValue(game)!;
            if (level >= 0 || level == int.MinValue)
                return null;
            var world = OutlandersGameApi.Singleton(_worldType);
            if (world == null || _isUnityObjectAlive.Invoke(null, new[] { world }) is not true ||
                _worldIsEndless.GetValue(null) is not true || _initialized.GetValue(world) is not true ||
                _instanceId.Invoke(world, null) is not int identity)
                return null;
            return new Sandbox(game, level, identity);
        }

        internal string GetSavePath(int level)
        {
            var actual = _levelFileName.Invoke(null, new object[] { level }) as string;
            var index = (int)EndlessIndex.Invoke(null, new object[] { level })!;
            if (string.IsNullOrEmpty(actual) || !Path.IsPathRooted(actual) ||
                !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(Path.GetDirectoryName(actual)), "Endless") ||
                !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(actual),
                    "Endless_" + index.ToString(CultureInfo.InvariantCulture) + ".dat"))
                throw new InvalidOperationException("Outlanders has no active Sandbox save profile.");
            return Path.GetFullPath(actual);
        }
    }
}
