using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using TS3AudioBot;
using TS3AudioBot.Audio;
using TS3AudioBot.ResourceFactories;
using Newtonsoft.Json;

public class PlayControl
{
    private const int MaxConsecutiveFailures = 10;
    private PlayManager playManager;
    private InvokerData invoker;
    private Ts3Client ts3Client;
    private List<MusicInfo> songList = new List<MusicInfo>();
    private NLog.Logger Log;
    private Mode mode;
    private int currentPlay = 0;
    private MusicInfo currentPlayMusicInfo;
    private PlayListMeta playListMeta;
    private Guid queueRevision = Guid.NewGuid();

    public PlayControl(PlayManager playManager, Ts3Client ts3Client, NLog.Logger log)
    {
        Log = log;
        this.playManager = playManager;
        this.ts3Client = ts3Client;
    }

    public MusicInfo GetCurrentPlayMusicInfo()
    {
        return currentPlayMusicInfo;
    }

    public InvokerData Getinvoker()
    {
        return this.invoker;
    }

    public void SetInvoker(InvokerData invoker)
    {
        this.invoker = invoker;
    }

    public Mode GetMode()
    {
        return this.mode;
    }

    public void SetMode(Mode mode)
    {
        if (this.mode != mode)
            queueRevision = Guid.NewGuid();
        this.mode = mode;
    }

    public void SetPlayList(PlayListMeta meta, List<MusicInfo> list=null)
    {
        playListMeta = meta;
        if (list != null)
        {
            songList = new List<MusicInfo>(list);
        } else
        {
            songList = new List<MusicInfo>(meta.MusicList);
        }
        currentPlay = 0;
        if (mode == Mode.RandomPlay || mode == Mode.RandomLoopPlay)
        {
            Utils.ShuffleArrayList(songList);
        }
        queueRevision = Guid.NewGuid();
    }

    public List<MusicInfo> GetPlayList()
    {
        return songList;
    }

    public void AddMusic(MusicInfo musicInfo, bool insert = true)
    {
        songList.RemoveAll(m => m.Id == musicInfo.Id);
        if (insert)
            songList.Insert(0, musicInfo);
        else
            songList.Add(musicInfo);
        queueRevision = Guid.NewGuid();
    }

    public Task PlayNextMusic() => PlayNextMusic(0);

    private async Task PlayNextMusic(int failed, string requestedTrack = null)
    {
        for (; failed < MaxConsecutiveFailures && songList.Count > 0; failed++)
        {
            if (await TryPlayMusic(GetNextMusic()))
            {
                if (requestedTrack != null)
                    await ReportPlaybackFailure($"播放音乐失败 [{requestedTrack}]，已切换到下一首");
                return;
            }
        }
        if (songList.Count > 0)
            await ReportPlaybackFailure($"连续 {MaxConsecutiveFailures} 首播放失败，已停止自动跳过");
        else if (requestedTrack != null && failed == 1)
            await ReportPlaybackFailure($"播放音乐失败 [{requestedTrack}]");
        else if (failed > 0)
            await ReportPlaybackFailure($"有 {failed} 首歌曲无法播放，待播列表已空");
    }

    public async Task PlayMusic(MusicInfo musicInfo)
    {
        if (!await TryPlayMusic(musicInfo))
            await PlayNextMusic(1, TrackLabel(musicInfo));
    }

    private async Task ReportPlaybackFailure(string message)
    {
        Log.Warn(message);
        try
        {
            await ts3Client.SendChannelMessage(message);
        }
        catch (Exception e)
        {
            Log.Warn(e, "Send playback failure summary error");
        }
    }

    private static string TrackLabel(MusicInfo musicInfo) =>
        string.IsNullOrWhiteSpace(musicInfo.Name) ? musicInfo.Id : musicInfo.Name;

    private async Task<bool> TryPlayMusic(MusicInfo musicInfo)
    {
        try
        {
            var invoker = Getinvoker();
            await musicInfo.InitMusicInfo();
            string musicUrl = await musicInfo.GetMusicUrl();
            Log.Info($"Music name: {musicInfo.Name}, picUrl: {musicInfo.Image}, url: {musicUrl}");

            if (string.IsNullOrWhiteSpace(musicUrl))
                throw new InvalidOperationException("歌曲没有可播放的音频地址");
            if (musicUrl.StartsWith("error"))
                throw new InvalidOperationException(musicUrl);

            await playManager.Play(invoker, new MediaPlayResource(musicUrl, musicInfo.GetMusicInfo(), await musicInfo.GetImage(), false));
        }
        catch (Exception e)
        {
            Log.Error(e, $"PlayMusic error [{TrackLabel(musicInfo)}]");
            // Loop modes may have already put this track back into the queue.
            if (songList.Remove(musicInfo))
                queueRevision = Guid.NewGuid();
            return false;
        }

        currentPlayMusicInfo = musicInfo;
        try
        {
            await ts3Client.SendChannelMessage($"► 正在播放：{musicInfo.GetFullNameBBCode()}");

            string desc;
            if (musicInfo.InPlayList)
            {
                desc = $"[{currentPlay}/{songList.Count}] {musicInfo.GetFullName()}";
            }
            else
            {
                desc = musicInfo.GetFullName();
            }
            await ts3Client.ChangeDescription(desc);
            try
            {
                await MainCommands.CommandBotAvatarSet(ts3Client, musicInfo.Image);
            } catch (Exception e)
            {
                Log.Error(e, "Set avatar error");
            }
        }
        catch (Exception e)
        {
            Log.Error(e, "Update playback status error");
        }
        return true;
    }

    public List<MusicInfo> GetNextPlayList(int limit = 3)
    {
        var list = new List<MusicInfo>();
        limit = Math.Min(limit, songList.Count);
        for (int i = 0; i < limit; i++)
        {
            list.Add(songList[i]);
        }
        return list;
    }

    private MusicInfo GetNextMusic()
    {
        queueRevision = Guid.NewGuid();
        MusicInfo result = songList[0];
        songList.RemoveAt(0);
        if (mode == Mode.SeqLoopPlay || mode == Mode.RandomLoopPlay) // 循环的重新加入列表
        {
            songList.Add(result);
            currentPlay += 1;
        }
        else
        {
            currentPlay = 1; // 不是循环播放就固定当前播放第一首
        }

        if (mode == Mode.RandomLoopPlay) // 如果播放计次达到播放列表最大就重新排序
        {
            if (currentPlay >= songList.Count)
            {
                Utils.ShuffleArrayList(songList);
                currentPlay = 1; // 重排了就从头开始
            }
        }

        return result;
    }

    public async Task<string> GetPlayListString()
    {
        var musicList = GetNextPlayList();
        var musicInfo = GetCurrentPlayMusicInfo();
        var descBuilder = new StringBuilder();
        descBuilder.AppendLine(musicInfo == null || !playManager.IsPlaying
            ? "\n当前没有正在播放的网易云歌曲"
            : $"\n当前正在播放：{musicInfo.GetFullNameBBCode()}");
        var modeStr = mode switch
        {
            Mode.SeqPlay => "顺序播放",
            Mode.SeqLoopPlay => "当顺序循环",
            Mode.RandomPlay => "随机播放",
            Mode.RandomLoopPlay => "随机循环",
            _ => $"未知模式{mode}",
        };
        descBuilder.AppendLine($"当前播放模式：{modeStr}");
        descBuilder.Append("播放列表 ");
        if (playListMeta != null)
        {
            descBuilder.Append($"[URL={playListMeta.Url}]{playListMeta.Name}[/URL] ");
        }
        descBuilder.AppendLine($"[{currentPlay}/{songList.Count}]");


        for (var i = 0; i < musicList.Count; i++)
        {
            var music = musicList[i];
            try
            {
                await music.InitMusicInfo();
                descBuilder.AppendLine($"{i + 1}: {music.GetFullNameBBCode()}");
            }
            catch (Exception e)
            {
                Log.Error(e, "Read queued track details error");
                descBuilder.AppendLine($"{i + 1}: {TrackLabel(music)}（无法获取歌曲详情）");
            }
        }

        return descBuilder.ToString();
    }

    public async Task<string> GetPanelQueue(int offset)
    {
        const int PageSize = 6;
        var revision = queueRevision.ToString("N");
        var total = songList.Count;
        var playbackMode = (int)mode;
        var items = songList.Skip(offset).Take(PageSize).ToArray();
        var titles = await Task.WhenAll(items.Select(async music =>
        {
            if (string.IsNullOrWhiteSpace(music.Name) && music.PanelDetailsRetryAt <= DateTime.UtcNow)
            {
                try
                {
                    await music.InitMusicInfo();
                }
                catch (Exception e)
                {
                    music.PanelDetailsRetryAt = DateTime.UtcNow.AddSeconds(15);
                    Log.Debug(e, "Read panel queue track details error");
                }
            }
            return string.IsNullOrWhiteSpace(music.Name) ? TrackLabel(music) + "（无法获取歌曲详情）" : music.GetFullName();
        }));
        var ids = items.Select(music => music.QueueEntryId.ToString("N")).ToArray();
        return JsonConvert.SerializeObject(new { revision, total, mode = playbackMode, offset, titles, ids });
    }

    public bool EditPanelQueue(Guid expectedRevision, Guid entryId, bool moveNext)
    {
        if (expectedRevision != queueRevision)
            return false;
        int index = songList.FindIndex(music => music.QueueEntryId == entryId);
        if (index < 0)
            return false;
        if (moveNext && index == 0)
            return true;
        var music = songList[index];
        songList.RemoveAt(index);
        if (moveNext)
            songList.Insert(0, music);
        queueRevision = Guid.NewGuid();
        return true;
    }

    public void Clear()
    {
        songList.Clear();
        queueRevision = Guid.NewGuid();
    }
}
