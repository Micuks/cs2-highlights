using CsHighlights.History;

internal static class LoadTests
{
    public static void Run()
    {
        int checks = 0;
        void Check(bool ok)
        {
            if (!ok) throw new Exception($"Load check #{checks} failed");
            checks++;
        }
        void Invalid(Action run)
        {
            try { run(); }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
            {
                checks++;
                return;
            }
            throw new Exception("Missing or invalid load data must defer work");
        }

        Check(SystemLoad.CpuPercent(1500, 2000) == 25);
        Invalid(() => SystemLoad.CpuPercent(0, 0));
        Invalid(() => SystemLoad.CpuPercent(-1, 200));
        Invalid(() => SystemLoad.CpuPercent(200, 199));
        Check(new LoadPolicy().Allow(34.99, 29.99));
        Check(!new LoadPolicy().Allow(35, 0));
        Check(!new LoadPolicy().Allow(0, 30));
        Check(!new LoadPolicy().Allow(double.NaN, 2));
        Check(!new LoadPolicy().Allow(0, double.PositiveInfinity));
        var running = new LoadPolicy();
        Check(running.Allow(9, 0.5));
        Check(running.Allow(45, 40));
        Check(running.Allow(71, 20));
        Check(running.Allow(40, 0));
        Check(running.Allow(60, 0));
        Check(!running.Allow(60, 0));
        var graphics = new LoadPolicy();
        Check(graphics.Allow(0, 0) && graphics.Allow(5, 50) && !graphics.Allow(0, 51));
        var spike = new LoadPolicy();
        Check(spike.Allow(3, 9) && !spike.Allow(85, 0));
        var spikeGpu = new LoadPolicy();
        Check(spikeGpu.Allow(5, 8) && !spikeGpu.Allow(0, 85));

        const string main = "luid_0x0_0x1_phys_0_eng_0_engtype_3D";
        Check(SystemLoad.GpuPercent([
            ("pid_1_" + main, 9), ("pid_2_" + main, 17),
            ("pid_3_luid_0x0_0x2_phys_0_eng_0_engtype_3D", 20),
            ("pid_3_luid_0x0_0x1_phys_0_eng_1_engtype_Compute 1", 15),
            ("pid_4_luid_0x0_0x1_phys_0_eng_2_engtype_Video Decode 1", 95)
        ]) == 26);
        Check(SystemLoad.GpuPercent([("pid_1_" + main, 70), ("pid_2_" + main, 31)]) == 100);
        Check(SystemLoad.GpuPercent([("pid_1_luid_0x0_0x1_phys_0_eng_1_engtype_High Priority Compute", 41)]) == 41);
        Invalid(() => SystemLoad.GpuPercent([]));
        Invalid(() => SystemLoad.GpuPercent([("invalid", 0), ("pid_1_" + main, double.NaN)]));
        Console.WriteLine($"OK: {checks} load checks");
    }
}
