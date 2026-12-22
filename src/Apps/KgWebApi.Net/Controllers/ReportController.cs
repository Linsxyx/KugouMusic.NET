using KuGou.Net.Clients;
using Microsoft.AspNetCore.Mvc;

namespace KgWebApi.Net.Controllers;

[ApiController]
public class ReportController(ReportClient reportClient) : ControllerBase
{
    /// <summary>
    ///     提交听歌历史。(没什么用，历史记录存本地比较好)
    /// </summary>
    /// <param name="mixSongId">专辑音乐 id (album_audio_id/MixSongID 均可以)。</param>
    /// <param name="timestamp">当前时间戳。</param>
    /// <param name="playCount">当前播放次数。</param>
    /// <returns>提交听歌历史结果。</returns>
    [HttpPost("playhistory/upload")]
    public async Task<IActionResult> PlayHistoryUpload(
        [FromQuery(Name = "mxid")] long mixSongId,
        [FromQuery(Name = "time")] long? timestamp = null,
        [FromQuery(Name = "pc")] int playCount = 1)
    {
        var result = await reportClient.UploadPlayHistoryAsync(mixSongId, timestamp, playCount);
        return Ok(result);
    }

    /// <summary>
    ///     获取继续播放信息（对应手机版首页显示继续播放入口）。
    /// </summary>
    /// <param name="pagesize">每页页数。</param>
    /// <returns>继续播放信息。</returns>
    [HttpPost("lastest/songs/listen")]
    public async Task<IActionResult> LatestSongsListen([FromQuery] int pagesize = 30)
    {
        var result = await reportClient.GetLatestSongsAsync(pagesize);
        return Ok(result);
    }

    /// <summary>
    ///     查询或同步听歌等级时长（传 d_sec 和 diff_sec 时为上报模式）。
    /// </summary>
    /// <returns>听歌等级信息或上报结果。</returns>
    [HttpPost("listen/timeadd")]
    public async Task<IActionResult> ListenTimeAdd(
        [FromQuery(Name = "d_sec")] long? dSec = null,
        [FromQuery(Name = "diff_sec")] int? diffSec = null)
    {
        var result = await reportClient.AddListenTimeAsync(dSec, diffSec);
        return Ok(result);
    }

    /// <summary>
    ///     概念版云端听歌历史上传/删除（op=1 新增，op=0 删除）。
    /// </summary>
    [HttpPost("youth/playhistory/upload")]
    public async Task<IActionResult> YouthPlayHistoryUpload(
        [FromQuery(Name = "mxid")] long mixSongId,
        [FromQuery(Name = "ot")] long? operatedAt = null,
        [FromQuery(Name = "pc")] int playCount = 1,
        [FromQuery(Name = "op")] int operation = 1)
    {
        var result = await reportClient.UploadYouthPlayHistoryAsync(mixSongId, operatedAt, playCount, operation);
        return Ok(result);
    }

    /// <summary>
    ///     CSCC lite 真实播放事件上报（start / end）。
    /// </summary>
    [HttpPost("user/listen/report")]
    public async Task<IActionResult> ListenReport(
        [FromQuery(Name = "event")] string eventType,
        [FromQuery(Name = "mixsongid")] long mixSongId,
        [FromQuery(Name = "duration")] long? durationMs = null,
        [FromQuery(Name = "state")] string state = "完整播放")
    {
        var result = await reportClient.ReportListenEventAsync(eventType, mixSongId, durationMs, state);
        return Ok(result);
    }
}
