using System.Reflection;
using Il2Cpp;
using OutlandersMultiplayer.Mod.Game;

namespace OutlandersMultiplayer.Tests
{
    internal static class SandboxWorldBridgeTests
    {
        private const BindingFlags Private = BindingFlags.NonPublic;

        internal static void ShutdownRemovesOwnedMirror()
        {
            using var sandbox = new SandboxFixture();
            var mirror = sandbox.OpenGuest();
            foreach (var suffix in new[] { ".meta", ".backup", ".meta.backup" }) File.WriteAllText(mirror + suffix, "guest");

            sandbox.Bridge.Shutdown();
            sandbox.Bridge.Shutdown();

            Require(SaveManager.Persisted == (-1, -1), "the original profile was not saved");
            Require(File.ReadAllText(sandbox.Original) == "local", "the local sandbox was changed");
            Require(!Directory.EnumerateFiles(sandbox.Directory, Path.GetFileName(mirror) + "*").Any(), "guest files remained");
            Require(!sandbox.SaveMapAllowed(-2), "a late native write could recreate the guest mirror");
            SaveManager.SaveGameID = "another-profile";
            Require(sandbox.SaveMapAllowed(-2), "a late write to another profile was blocked");
        }

        internal static void ShutdownProtectsUnrestoredProfile()
        {
            using var sandbox = new SandboxFixture();
            var mirror = sandbox.OpenGuest();
            SaveManager.AllowProfileWrite = false;

            sandbox.Bridge.Shutdown();

            Require(File.Exists(mirror), "the mirror was deleted while the profile still referenced it");
            Require(SaveManager.Current.lastPlayed == -2 && SaveManager.Current.LastSandboxPlayed == -2,
                "the in-memory profile was not rolled back after the failed write");
            Require(SaveManager.Persisted == (-2, -2), "the failed profile update changed the persisted values");
        }

        internal static void AbandonedLoadKeepsPriorSandbox()
        {
            using var sandbox = new SandboxFixture();
            sandbox.StartLoad();
            sandbox.Bridge.Leave();
            Game.Instance.loading = false;
            typeof(SandboxWorldBridge).GetField("_leaveAfter", BindingFlags.Instance | Private)!.SetValue(sandbox.Bridge, 0L);

            Require(sandbox.RedirectLoad(-1) == -1, "a late unrelated map request was redirected while idle");
            sandbox.Bridge.Update();

            Require(Game.Instance.MenuReturns == 0 && WorldBehaviour.Instance?.GetInstanceID() == 111 &&
                Game.Instance.CurrentLevel == -1 && Equals(Game.Instance.EndlessData, "local settings"),
                "a cancelled load changed or closed the prior local sandbox");
            var mirror = sandbox.OpenGuest();
            Require(File.Exists(mirror) && Game.Instance.MenuReturns == 0, "the next join was interrupted by the old leave");
        }

        internal static void GuestJoinWaitsForNativeLoading()
        {
            using var sandbox = new SandboxFixture();
            Game.Instance.loading = true;
            sandbox.QueueLoad();
            sandbox.Bridge.Update();
            sandbox.Bridge.Update();
            Require(Game.Instance.CurrentLevel == -1 && System.IO.Directory.GetFiles(sandbox.Directory).Length == 1,
                "the pending join touched the current save during a native transition");

            sandbox.Bridge.Leave();
            Game.Instance.loading = false;
            sandbox.Bridge.Update();
            Require(Game.Instance.CurrentLevel == -1 && !Game.Instance.loading,
                "the cancelled pending join opened after the native transition");

            Game.Instance.loading = true;
            sandbox.QueueLoad();
            sandbox.Bridge.Update();
            Game.Instance.loading = false;
            sandbox.Bridge.Update();
            Require(Game.Instance.loading, "the pending join did not start when the native transition completed");
            var mirror = sandbox.FinishLoad();
            Require(File.Exists(mirror) && File.ReadAllText(sandbox.Original) == "local",
                "the pending join did not open its own sandbox copy");
        }

        internal static void QuickGuestRejoinRestoresLocalProfile()
        {
            using var sandbox = new SandboxFixture();
            var oldMirror = sandbox.OpenGuest();
            Game.Instance.loading = true;
            Game.Instance.CurrentLevel = 0;
            WorldBehaviour.Instance = null;
            SaveManager.Current.lastPlayed = 27;

            sandbox.QueueLoad();
            sandbox.Bridge.Update();
            Game.Instance.loading = false;
            sandbox.Bridge.Update();
            Require(File.Exists(oldMirror), "the test needs the old copy at the time the next bookmark is read");
            var newMirror = sandbox.FinishLoad();
            typeof(SandboxWorldBridge).GetField("_nextCleanup", BindingFlags.Instance | Private)!.SetValue(sandbox.Bridge, 0L);
            sandbox.Bridge.Update();
            Require(!File.Exists(oldMirror) && File.Exists(newMirror), "the old guest copy was not cleaned up first");

            sandbox.Bridge.Shutdown();
            Require(SaveManager.Persisted == (27, -1), "quick rejoin restored a guest level or overwrote a local profile selection");
            Require(!File.Exists(newMirror) && File.ReadAllText(sandbox.Original) == "local",
                "quick rejoin cleanup changed the local sandbox or left an orphaned copy");
        }

        private static void Require(bool condition, string error)
        {
            if (!condition) throw new InvalidOperationException(error);
        }

        private sealed class SandboxFixture : IDisposable
        {
            public string Directory { get; } = Path.Combine(Path.GetTempPath(), $"outlanders-test-{Guid.NewGuid():N}", "Endless");
            public SandboxWorldBridge Bridge { get; }
            public string Original => SaveManager.LevelFileName(-1);
            private bool _loaded;
            private int _nextWorldIdentity = 222;

            public SandboxFixture()
            {
                System.IO.Directory.CreateDirectory(Directory);
                SaveManager.Directory = Directory;
                SaveManager.SaveGameID = "local-profile";
                SaveManager.Current = new SaveGame { lastPlayed = -1, LastSandboxPlayed = -1 };
                SaveManager.AllowProfileWrite = true;
                SaveManager.Persisted = (-1, -1);
                File.WriteAllText(Original, "local");
                Game.Instance = new Game { CurrentLevel = -1, EndlessData = "local settings" };
                WorldBehaviour.Instance = new WorldBehaviour(111);

                Bridge = new SandboxWorldBridge(_ => { });
                var binding = typeof(SandboxWorldBridge).GetNestedType("Binding", Private)!;
                var native = Activator.CreateInstance(binding, BindingFlags.Instance | Private, null,
                    new object[] { typeof(Game).Assembly }, null);
                typeof(SandboxWorldBridge).GetField("_api", BindingFlags.Instance | Private)!.SetValue(Bridge, native);
            }

            public void QueueLoad()
            {
                _loaded = false;
                Bridge.Load(new byte[] { 1, 2, 3 }, () => _loaded = true, error => throw new InvalidOperationException(error));
            }

            public void StartLoad()
            {
                QueueLoad();
                Bridge.Update();
                Require(Game.Instance.loading, "the fake native guest load did not start");
            }

            public string OpenGuest()
            {
                StartLoad();
                return FinishLoad();
            }

            public string FinishLoad()
            {
                var target = Game.Instance.CurrentLevel;
                Require(RedirectLoad(-1) == target, "the native load was not routed to the temporary slot");
                Require(RedirectLoad(-1) == -1, "a second native map load was redirected");
                WorldBehaviour.Instance = new WorldBehaviour(_nextWorldIdentity++);
                Game.Instance.loading = false;
                Bridge.Update();
                Require(_loaded, "the completed guest world was not bound");
                return SaveManager.LevelFileName(target);
            }

            public int RedirectLoad(int level)
            {
                object[] args = { level };
                typeof(SandboxWorldBridge).GetMethod("LoadGuestMapPrefix", BindingFlags.Static | Private)!.Invoke(null, args);
                return (int)args[0];
            }

            public bool SaveMapAllowed(int level) =>
                typeof(SandboxWorldBridge).GetMethod("SaveGuestMapPrefix", BindingFlags.Static | Private)!
                    .Invoke(null, new object[] { level }) is true;

            public void Dispose()
            {
                foreach (var save in System.IO.Directory.EnumerateFiles(Directory)) File.Delete(save);
                System.IO.Directory.Delete(Directory);
                System.IO.Directory.Delete(Path.GetDirectoryName(Directory)!);
            }
        }
    }
}

// Native API stand-ins exercise the actual bridge and disk operations without a game process.
namespace Il2Cpp
{
    internal sealed class Game
    {
        public static Game Instance { get; set; } = new();
        public int CurrentLevel { get; set; }
        public object? EndlessData { get; set; }
        public bool loading { get; set; }
        public int MenuReturns { get; private set; }
        public void SaveMap() { }

        public void ContinueLevel(int level)
        {
            CurrentLevel = level;
            loading = true;
            SaveManager.Current.lastPlayed = level;
            SaveManager.Current.LastSandboxPlayed = level;
            SaveManager.SaveGame(SaveManager.Current, SaveManager.SaveGameID);
        }

        public void LoadMainMenu() => MenuReturns++;
    }

    internal sealed class WorldBehaviour(int identity)
    {
        public static WorldBehaviour? Instance { get; set; }
        public static bool Endless => true;
        public bool InitializeComplete => true;
        public MapViewManager MapViewManager { get; } = new();
        public int GetInstanceID() => identity;
        public static implicit operator bool(WorldBehaviour? world) => world != null;
    }

    internal sealed class MapViewManager { public void DisableAllViews() { } }
    internal sealed class MapSave { }
    internal sealed class MapSaveMinimal
    {
        public bool IsSane() => true;
        public object GetEndlessData() => new();
    }

    internal sealed class SaveGame
    {
        public int lastPlayed { get; set; }
        public int LastSandboxPlayed { get; set; }
    }

    internal static class SaveManager
    {
        public static string Directory { get; set; } = string.Empty;
        public static string SaveGameID { get; set; } = string.Empty;
        public static SaveGame Current { get; set; } = new();
        public static (int, int) Persisted { get; set; }
        public static bool AllowProfileWrite { get; set; }
        public static int EndlessIndex(int value) => -1 - value;
        public static string LevelFileName(int level) => Path.Combine(Directory, $"Endless_{EndlessIndex(level)}.dat");
        public static MapSaveMinimal LoadMapMinimal(string path) => new();
        public static MapSave LoadMap(int level) => new();
        public static void SaveMap(int level, MapSave map, long timestamp) { }

        public static bool SaveGame(SaveGame profile, string id)
        {
            if (!AllowProfileWrite) return false;
            Persisted = (profile.lastPlayed, profile.LastSandboxPlayed);
            return true;
        }
    }

    internal static class GameServices
    {
        public static void UploadLocalSaveGameToCloud(string id) { }
        public static void UploadLevelToCloud(int level, string path) { }
    }
}

namespace HarmonyLib
{
    internal sealed class HarmonyMethod { public HarmonyMethod(MethodInfo method) { } }
    internal sealed class Harmony
    {
        public Harmony(string id) { }
        public void Patch(MethodInfo target, HarmonyMethod prefix) { }
        public void UnpatchSelf() { }
    }
}
