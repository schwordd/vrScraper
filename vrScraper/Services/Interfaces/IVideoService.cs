using vrScraper.DB.Models;
using System;
using static vrScraper.Services.VideoService;

namespace vrScraper.Services.Interfaces
{
  public interface IVideoService
  {
    Task Initialize();
    Task ReloadVideos();
    /// <summary>Reloads only the given videos and their duplicate groups (fast, after merge/unmerge).</summary>
    Task RefreshVideos(IReadOnlyCollection<long> videoIds);
    /// <summary>All videos without merged duplicates - what UI, tabs and VR players show.</summary>
    Task<List<DbVideoItem>> GetVideoItems();
    /// <summary>All videos including merged duplicates (fallback sources, duplicate management).</summary>
    Task<List<DbVideoItem>> GetAllVideoItemsIncludingMerged();
    Task<DbVideoItem?> GetVideoById(long id);
    /// <summary>Like GetVideoById, but a merged duplicate resolves to the video it was merged into.</summary>
    Task<DbVideoItem?> ResolveVideo(long id);
    Task<List<(DbTag Tag, long Count)>> GetTagInfos();
    Task<List<(DbStar Star, long Count)>> GetActorInfos();
    /// <summary>Permanently deletes a video (a merged copy takes its place). The UI uses HideVideo instead.</summary>
    Task DeleteVideo(long id);
    /// <summary>"Delete" for the user: hides the video/group everywhere; scrapes never add it again; restorable.</summary>
    Task HideVideo(long id);
    Task UnhideVideo(long id);
    Task<List<DbVideoItem>> GetHiddenVideos();
    Task<bool> UpdateVideoLikeStatus(long id, bool liked);
    Task<bool> MarkVideoWatched(long id);
    Task<bool> UpdateVideoErrorCount(long id);
    Task<bool> UpdateVideoRating(long id, double rating);

    void SetPlayedVideo(DbVideoItem vid, [System.Runtime.CompilerServices.CallerMemberName] string? caller = null, string? callerSource = null);
    DbVideoItem? FinishCurrentPlayback();

    DbVideoItem LikeVideo(DbVideoItem vid);
    DbVideoItem DislikeVideo(DbVideoItem vid);
    DbVideoItem FavVideo(DbVideoItem vid);

    DbVideoItem? CurrentLiveVideo { get; }
    event LiveVideoChanged OnLiveVideoChanged;
  }
}
