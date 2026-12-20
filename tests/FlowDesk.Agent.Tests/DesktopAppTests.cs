using FlowDesk.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FlowDesk.Services
{
    /// <summary>Stands in for the desktop app's log in these tests.</summary>
    internal static class AppLogging
    {
        public static ILogger<T> For<T>() => NullLogger<T>.Instance;
    }
}

namespace FlowDesk.Agent.Tests
{
    /// <summary>One FlowDesk per user on a Mac or Linux, and the pairing-token message on each system.</summary>
    public sealed class DesktopAppTests : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "fd-si-" + Guid.NewGuid().ToString("N")[..8]);

        public void Dispose()
        {
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
        }

        [Fact]
        public void A_second_start_is_refused_and_brings_the_first_window_forward()
        {
            if (OperatingSystem.IsWindows()) return; // Windows uses its named mutex and event
            using var first = SingleInstance.TryAcquireUnix(_folder);
            Assert.NotNull(first);
            using var shown = new SemaphoreSlim(0);
            first.ListenForShowRequests(() => shown.Release());

            Assert.Null(SingleInstance.TryAcquireUnix(_folder));
            Assert.True(shown.Wait(TimeSpan.FromSeconds(5)), "the first instance was not asked to show its window");
            Assert.Null(SingleInstance.TryAcquireUnix(_folder));
            Assert.True(shown.Wait(TimeSpan.FromSeconds(5)), "the first instance was not asked a second time");
        }

        [Fact]
        public void Once_the_first_instance_ends_the_next_start_runs()
        {
            if (OperatingSystem.IsWindows()) return;
            var first = SingleInstance.TryAcquireUnix(_folder);
            Assert.NotNull(first);
            first.ListenForShowRequests(() => { });
            first.Dispose();

            using var next = SingleInstance.TryAcquireUnix(_folder);
            Assert.NotNull(next);
        }

        [Fact]
        public void A_socket_left_by_an_instance_that_crashed_does_not_block_the_next_start()
        {
            if (OperatingSystem.IsWindows()) return;
            Directory.CreateDirectory(_folder);
            var socketPath = Path.Combine(_folder, "desktop.sock");
            File.WriteAllText(socketPath, ""); // what a crash leaves: the socket's file, with nothing listening
            Assert.True(File.Exists(socketPath));

            using var next = SingleInstance.TryAcquireUnix(_folder);
            Assert.NotNull(next);
            using var shown = new SemaphoreSlim(0);
            next.ListenForShowRequests(() => shown.Release());
            Assert.Null(SingleInstance.TryAcquireUnix(_folder));
            Assert.True(shown.Wait(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public void A_start_that_waits_for_the_previous_instance_runs_once_it_ends()
        {
            if (OperatingSystem.IsWindows()) return;
            var first = SingleInstance.TryAcquireUnix(_folder);
            Assert.NotNull(first);
            _ = Task.Delay(500).ContinueWith(_ => first.Dispose());

            using var next = SingleInstance.TryAcquireUnix(_folder, TimeSpan.FromSeconds(10));
            Assert.NotNull(next);
        }

        [Fact]
        public void The_private_folder_is_readable_by_this_user_only()
        {
            if (OperatingSystem.IsWindows()) return;
            using var first = SingleInstance.TryAcquireUnix(_folder);
            Assert.NotNull(first);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_folder));
        }

        [Theory]
        [InlineData(DesktopPlatform.Windows, "another Windows user or computer", "Keychain")]
        [InlineData(DesktopPlatform.MacOS, "Keychain", "Windows")]
        [InlineData(DesktopPlatform.Linux, "desktop keyring", "Windows")]
        public void An_unreadable_pairing_token_is_explained_in_the_words_of_each_system(DesktopPlatform platform, string says, string never)
        {
            var message = PairingTokenProblem.Unreadable(platform);
            Assert.Contains(says, message);
            Assert.DoesNotContain(never, message);
            Assert.EndsWith("pair again", message);
        }
    }
}
