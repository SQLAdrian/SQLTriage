/* In the name of God, the Merciful, the Compassionate */

using System.Threading.Tasks;
using SQLTriage.Data;
using SQLTriage.Data.Models;
using Xunit;

namespace SQLTriage.Tests
{
    public class QuickCheckProgressTests
    {
        [Fact]
        public void PlannedFour_AdvancesPerCompletion_ClampsAt99_AndCompletesAt100()
        {
            using var svc = new QuickCheckStateService();
            svc.BeginProgress(4);

            svc.HandleCheckCompleted(new CheckResult());
            Assert.Equal(25, svc.Progress);

            svc.HandleCheckCompleted(new CheckResult());
            Assert.Equal(50, svc.Progress);

            svc.HandleCheckCompleted(new CheckResult());
            Assert.Equal(75, svc.Progress);

            svc.HandleCheckCompleted(new CheckResult());
            Assert.Equal(99, svc.Progress);

            svc.CompleteProgress();
            Assert.Equal(100, svc.Progress);
        }

        [Fact]
        public void PlannedZero_CompletionsLeaveProgressAtZero()
        {
            using var svc = new QuickCheckStateService();
            svc.BeginProgress(0);

            svc.HandleCheckCompleted(new CheckResult());
            svc.HandleCheckCompleted(new CheckResult());
            svc.HandleCheckCompleted(new CheckResult());

            Assert.Equal(0, svc.Progress);
        }

        [Fact]
        public void BeginProgress_AfterFinishedRun_ResetsProgressAndCounter()
        {
            using var svc = new QuickCheckStateService();
            svc.BeginProgress(2);
            svc.HandleCheckCompleted(new CheckResult());
            svc.HandleCheckCompleted(new CheckResult());
            svc.CompleteProgress();
            Assert.Equal(100, svc.Progress);

            svc.BeginProgress(2);
            Assert.Equal(0, svc.Progress);

            svc.HandleCheckCompleted(new CheckResult());
            Assert.Equal(50, svc.Progress);
        }

        [Fact]
        public void ParallelCompletions_Reach99Atomically()
        {
            using var svc = new QuickCheckStateService();
            svc.BeginProgress(8);

            Parallel.For(0, 8, _ => svc.HandleCheckCompleted(new CheckResult()));

            Assert.Equal(99, svc.Progress);
        }

        [Fact]
        public void SettleProgress_RaisesToFloor_AndNeverLowers()
        {
            using var svc = new QuickCheckStateService();
            svc.BeginProgress(8);

            svc.HandleCheckCompleted(new CheckResult());
            svc.HandleCheckCompleted(new CheckResult());
            svc.HandleCheckCompleted(new CheckResult());

            svc.SettleProgress(4);
            Assert.Equal(50, svc.Progress);

            svc.SettleProgress(2);
            Assert.Equal(50, svc.Progress);
        }

        [Fact]
        public void InstanceFilter_IgnoresForeignInstance_AndMatchesCaseInsensitively()
        {
            using var svc = new QuickCheckStateService();
            svc.BeginProgress(2, new[] { "A" });

            svc.HandleCheckCompleted(new CheckResult { InstanceName = "B" });
            Assert.Equal(0, svc.Progress);

            svc.HandleCheckCompleted(new CheckResult { InstanceName = "a" });
            Assert.Equal(50, svc.Progress);
        }
    }
}
