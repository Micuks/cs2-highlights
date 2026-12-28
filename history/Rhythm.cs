namespace CsHighlights.History;

internal static class Rhythm
{
    // Put motion effects on short intervals only. Preserve the game clock and every chapter IDR.
    private static string Filters(int total, int[] transitions, int[] hits, (int First, int Last, bool Vertical)[] pans)
    {
        var graph = new List<string> { "settb=1/60", "setpts=N" };
        // Keep the leading input on its original clock. Only delay a second copy,
        // and let it contribute inside an effect. tmix can delay even disabled frames.
        void Trail(int delay, string opacity, string enabled)
        {
            graph.Add($"split=2[now{delay}][past{delay}];" +
                $"[past{delay}]tpad=start_mode=clone:start={delay},trim=end_frame={total},settb=1/60,setpts=N[trail{delay}];" +
                $"[now{delay}][trail{delay}]blend=all_mode=normal:all_opacity={opacity}:shortest=1:enable='{enabled}'");
        }
        static string Times(IEnumerable<(int First,int Last)> ranges) =>
            string.Join("+", ranges.Select(r => $"between(n,{r.First},{r.Last})"));
        static string Around(int[] frames,int left,int right) =>
            Times(frames.Select(n => (n-left,n+right)));

        // A cosine-eased push with opposite pan offsets on the two sides of a
        // cut. The frame stays within the image, with no reflected or black edges.
        foreach (int c in transitions)
        {
            string zoom = $"(0.042*(1+cos(PI*(in-{c+1})/10)))";
            string pan = $"if(lt(in,{c+1}),0.57,-0.57)";
            string left = $"'W*{zoom}*(1+{pan})'", right = $"'W*(1-{zoom}*(1-{pan}))'";
            string top = $"'H*{zoom}'", bottom = $"'H*(1-{zoom})'";
            graph.Add($"perspective=x0={left}:y0={top}:x1={right}:y1={top}:x2={left}:y2={bottom}:x3={right}:y3={bottom}:eval=frame:enable='between(n,{c-9},{c+9})'");
        }
        if (transitions.Length != 0 || pans.Length != 0)
            Trail(1, "0.76", Times(transitions.Select(c => (c - 4, c + 5)).Concat(pans.Select(p => (p.First, p.Last)))));
        if (transitions.Length > 0)
        {
            Trail(3, "0.70", Around(transitions,2,2));
            graph.Add($"gblur=sigma=3:sigmaV=0.75:enable='{Around(transitions,6,6)}'");
            graph.Add($"gblur=sigma=10:sigmaV=1.4:steps=2:enable='{Around(transitions,2,3)}'");
        }
        if (pans.Length > 0)
        {
            foreach (var group in pans.GroupBy(p => p.Vertical))
            {
                string axis = group.Key ? "0.35:sigmaV=1.7" : "1.7:sigmaV=0.35";
                graph.Add($"gblur=sigma={axis}:enable='{Times(group.Select(p => (p.First,p.Last)))}'");
            }
        }
        // A light color lift on impact, without zooming or blurring the target.
        if (hits.Length > 0)
        {
            graph.Add($"eq=brightness=0.018:contrast=1.045:saturation=1.12:enable='{Around(hits,0,3)}'");
            graph.Add($"eq=brightness=0.008:contrast=1.02:saturation=1.06:enable='{Around(hits,-4,8)}'");
        }
        return "[0:v:0]" + string.Join(",", graph) + $",trim=end_frame={total},setpts=N,format=yuv420p[edited]";
    }

    internal readonly record struct Effects(int Hits, int AlignedHits, int Cuts, int AlignedCuts,
        int Transitions, int Swipes);

    public static Effects Encode(string input, string music, Chapter[] chapters, int[] cuts,
        string tempMp4, Action<string[]> run, Action? check = null, bool platformClip = false, string? visuals = null)
    {
        if (chapters.Length == 0 || chapters[0].StartFrame != 0) throw new InvalidDataException();
        int total = chapters.Sum(c => c.Frames);
        if (total <= 0 || total > 60 * 1800) throw new InvalidDataException("Invalid edit duration.");
        int[] hits = chapters.SelectMany(c => c.KillFrames).Distinct().Order().ToArray();
        bool unmarked = hits.Length == 0;
        if (!unmarked && (hits[0] < 0 || hits[^1] >= total)) throw new InvalidDataException();
        // Early recordings have verified round boundaries, but no timing for
        // individual kills. Only use those boundaries to align the score.
        if (unmarked) cuts = [];
        cuts = cuts.Concat(chapters.Skip(1).Select(c => c.StartFrame)).Where(c => c > 0 && c < total)
            .Distinct().Order().ToArray();
        string work = Path.GetDirectoryName(Path.GetFullPath(tempMp4))!;
        string small = Path.Combine(work,"luma.gray"), source = Path.Combine(work,"game.f32le");
        string mix = Path.Combine(work,"mix.f32le"), filter = Path.Combine(work, "effects.txt");
        string[] safe = ["-nostdin", "-n", "-hide_banner", "-v", "error", "-xerror", "-filter_threads", "1",
            "-threads", "1", "-hwaccel","none", "-protocol_whitelist", "file", "-f", "mov", "-i", input];
        try
        {
            // Without hit guards, skip both luma decoding and motion blur.
            string[] luma = unmarked || visuals != null ? [] : ["-map", "0:v:0", "-vf", "scale=96:54:flags=area,format=gray",
                "-threads:v", "1", "-pix_fmt", "gray", "-f", "rawvideo", small];
            run([..safe, ..luma,
                "-map", "0:a:0", "-af", $"aresample=48000:async=1:first_pts=0,atrim=end_sample={total * 800}",
                "-c:a","pcm_f32le","-ar","48000","-ac","2","-f","f32le", source]);
            var pans = unmarked || visuals != null ? [] : Motion.Swipes(small, total, hits, cuts, check);
            PulseMix.Write(music,source,mix,total,hits,cuts,check, allowShortTail: platformClip && unmarked);
            check?.Invoke();
            var transitions = cuts.Where(c => hits.All(h => Math.Abs(h-c) > 23)).ToArray();
            if (visuals != null)
            {
                // Existing effects and chapter keyframes are already correct. Replace
                // just the audio using the matching unscored edit as the game stem.
                run(["-nostdin", "-n", "-v", "error", "-xerror", "-protocol_whitelist", "file",
                    "-f","mov","-i",visuals, "-f","f32le","-ar","48000","-ac","2","-i",mix,
                    "-map","0:v:0","-map","1:a:0","-map_metadata","-1","-map_chapters","-1","-c:v","copy",
                    "-c:a","aac","-threads:a","1","-b:a","192k","-movflags","+faststart","-f","mp4",tempMp4]);
            }
            else
            {
                string script = Filters(total, transitions, hits, pans);
                File.WriteAllText(filter,script);
                string[] graph = script.Length < 18000 ? ["-filter_complex",script] :
                    [OperatingSystem.IsWindows() ? "-/filter_complex" : "-filter_complex_script",filter];
                // An MP4 chapter must start on exactly that frame. A rounded decimal
                // timestamp can be a fraction of a microsecond after it on newer FFmpeg.
                string chaptersAt = "expr:" + string.Join("+", chapters.Select(c => $"eq(n,{c.StartFrame})"));
                run([..safe, "-protocol_whitelist","file","-f","f32le","-ar","48000","-ac","2","-i",mix,
                    "-filter_complex_threads","2",..graph,"-map","[edited]","-map","1:a:0","-map_metadata","-1",
                    "-map_chapters","-1","-c:v","libx264","-threads:v","2","-preset","veryfast","-crf","17",
                    "-pix_fmt","yuv420p","-bf","0","-g","60","-sc_threshold","0","-forced-idr","1",
                    "-force_key_frames",chaptersAt,"-video_track_timescale","60000","-r","60",
                    "-c:a","aac","-threads:a","1","-b:a","192k","-movflags","+faststart","-f","mp4",tempMp4]);
            }
            var timeline = Mp4.Video(tempMp4);
            if (timeline.Frames != total || Math.Abs(timeline.Duration * 60 - total) > .01 ||
                chapters.Any(c => !timeline.Keys.Any(t => Math.Abs(t*60 - c.StartFrame) < .01)))
                throw new InvalidDataException("Invalid rhythm timeline.");
            var score = Soundtrack.For(music);
            var aligned = PulseMix.Grid(total, hits, cuts, score).Where(score.Aligned).Select(a => a.Output).ToHashSet();
            bool Locked(int frame) => aligned.Contains(frame * 800);
            return new(hits.Length, hits.Count(Locked), cuts.Length, cuts.Count(Locked),
                visuals == null ? transitions.Length : 0, pans.Length);
        }
        finally
        {
            foreach (var scratch in new[] { small,source,mix,filter }) File.Delete(scratch);
        }
    }
}
