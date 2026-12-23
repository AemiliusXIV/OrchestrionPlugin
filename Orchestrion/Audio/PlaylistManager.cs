using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Plugin.Services;
using Orchestrion.Persistence;
using Orchestrion.Types;

namespace Orchestrion.Audio;

public static class PlaylistManager
{
	public static bool IsPlaying { get; private set; }
	public static Playlist? CurrentPlaylist => Configuration.Instance.Playlists.GetValueOrDefault(_currentPlaylist, null);
	public static int CurrentSongId => CurrentPlaylist?.Songs.ElementAtOrDefault(_currentSongIndex) ?? 0;
	public static int CurrentSongIndex => _currentSongIndex;
	public static Song CurrentSong => SongList.Instance.GetSong(CurrentSongId);
	public static TimeSpan ElapsedDuration => TimeSpan.FromMilliseconds(ElapsedMs);

	public static TimeSpan Duration
	{
		get
		{
			var id = CurrentSongId;
			if (LocalSong.IsLocalId(id))
				return Configuration.Instance.LocalSongs.TryGetValue(id, out var ls) ? ls.Duration : TimeSpan.Zero;
			return CurrentSong.Duration;
		}
	}

	private static string _currentPlaylist = string.Empty;
	private static int _playlistStartTrackCount;
	private static int _currentSongIndex;
	private static int _startedSongId;
	private static int _playlistTrackPlayCount;
	private static readonly List<int> _playbackHistory = new();
	private static int _indexInHistory = -1;
	private static long _currentSongStartTime;
	private static long CurrentSongEndTime => IsPlaying ? 0 : _currentSongStartTime + (int) CurrentSong.Duration.TotalMilliseconds;
	private static long ElapsedMs => Environment.TickCount64 - _currentSongStartTime;
	private static long RemainingMs => CurrentSongEndTime - Environment.TickCount64;

	static PlaylistManager()
	{
		DalamudApi.Framework.Update += Update;
	}
	
	public static void Dispose()
	{
		DalamudApi.Framework.Update -= Update;
	}

	private static void Update(IFramework ignore)
	{
		if (_currentPlaylist == string.Empty || CurrentPlaylist == null) return;
		if (_playlistStartTrackCount != CurrentPlaylist.Songs.Count)
		{
			ResetHistory();
			if (!FindStartedSong())
			{
				Next();
				return;
			}
		}

		if (ElapsedDuration <= Duration) return;
		DalamudApi.PluginLog.Debug($"{ElapsedDuration} > {Duration}");

		Next();
	}
	
	/// <summary>
	/// Realigns the wall-clock timer after the user seeks within a local song, so the
	/// playlist advances at the right moment instead of jumping early or late.
	/// </summary>
	public static void NotifyLocalSeek(TimeSpan position)
	{
		if (!IsPlaying) return;
		if (!LocalSong.IsLocalId(CurrentSongId)) return;
		_currentSongStartTime = Environment.TickCount64 - (long)position.TotalMilliseconds;
	}

	public static void Play(string playlistName)
	{
		if (BGMManager.InnMusicActive()) return;
		Set(playlistName, -1, isPlaying: true);
		Next();
	}

	public static void Play(string playlistName, int index)
	{
		if (BGMManager.InnMusicActive()) return;
		Set(playlistName, index, isPlaying: true);
		if (!TryStart(CurrentSongId))
			Next();
	}

	private static void Set(string playlistName, int index, bool isPlaying)
	{
		_currentPlaylist = playlistName;
		_playlistStartTrackCount = CurrentPlaylist?.Songs.Count ?? 0;
		_currentSongIndex = index;
		_playlistTrackPlayCount = 0;
		_playbackHistory.Clear();
		_indexInHistory = -1;
		IsPlaying = isPlaying;
	}

	private static void ResetHistory()
	{
		_playlistStartTrackCount = CurrentPlaylist?.Songs.Count ?? 0;
		_playbackHistory.Clear();
		_indexInHistory = -1;
	}

	public static void Previous()
	{
		if (_currentPlaylist == string.Empty || CurrentPlaylist == null) return;
		var id = GetPreviousSong();
		while (id != 0 && !TryStart(id))
			id = GetPreviousSong();
		if (id == 0)
			Stop();
	}

	public static void Next()
	{
		if (_currentPlaylist == string.Empty || CurrentPlaylist == null) return;
		var id = GetNextSong();
		for (var left = CurrentPlaylist.Songs.Count; id != 0 && !TryStart(id); left--)
		{
			if (left > 1)
			{
				id = SkipToNextSong();
				continue;
			}
			DalamudApi.ChatGui.PrintError($"[Orchestrion] Nothing in \"{CurrentPlaylist.Name}\" can be played.");
			id = 0;
		}

		if (id == 0)
			Stop();
	}

	private static bool TryStart(int id)
	{
		DalamudApi.PluginLog.Debug($"[PlaylistManager] [TryStart] id: {id} _currentSongIndex {_currentSongIndex}");
		if (!IsPlayable(id))
		{
			BGMManager.ReportUnplayable(id, once: true);
			return false;
		}
		if (!BGMManager.Play(id)) return false;

		_startedSongId = id;
		_currentSongStartTime = Environment.TickCount64;
		return true;
	}

	private static bool IsPlayable(int id)
	{
		if (LocalSong.IsLocalId(id))
			return Configuration.Instance.LocalSongs.TryGetValue(id, out var localSong) && File.Exists(localSong.FilePath);
		return SongList.Instance.TryGetSong(id, out var song) && song.FileExists;
	}

	/// <summary>
	/// Points the index at the started song again after songs were added or removed.
	/// Returns false if that song is gone, with the index set so that the song after it is next.
	/// </summary>
	private static bool FindStartedSong()
	{
		if (CurrentSongId == _startedSongId) return true;
		var index = CurrentPlaylist.Songs.IndexOf(_startedSongId);
		if (index >= 0)
		{
			_currentSongIndex = index;
			return true;
		}
		_currentSongIndex = Math.Min(_currentSongIndex, CurrentPlaylist.Songs.Count) - 1;
		return false;
	}

	public static void Stop()
	{
		BGMManager.Stop();
		Set("", -1, isPlaying: false);
	}
	
	public static void Reset()
	{
		Set("", -1, isPlaying: false);
	}

	private static int GetNextSong()
	{
		if (!IsPlaying || CurrentPlaylist.Songs.Count == 0) return 0;

		_playlistTrackPlayCount++;
		
		if (_playbackHistory.Count > 0 && _indexInHistory != _playbackHistory.Count - 1)
		{
			_currentSongIndex = _playbackHistory[++_indexInHistory];
			return CurrentPlaylist.Songs[_currentSongIndex];
		}
		
		DalamudApi.PluginLog.Debug($"[PlaylistManager] [GetNextSong] CurrentPlaylist.RepeatMode: {CurrentPlaylist?.RepeatMode} CurrentPlaylist.ShuffleMode: {CurrentPlaylist?.ShuffleMode}");
		var nextSong = GenerateNextSongId();
		_playbackHistory.Add(_currentSongIndex);
		_indexInHistory++;
		return nextSong;
	}

	/// <summary>Takes the song after one that can't be played, also with shuffle or repeat one.</summary>
	private static int SkipToNextSong()
	{
		var next = _currentSongIndex + 1;
		if (next >= CurrentPlaylist.Songs.Count)
		{
			if (CurrentPlaylist.RepeatMode == RepeatMode.Once) return 0;
			next = 0;
		}
		_currentSongIndex = next;
		_playbackHistory[_indexInHistory] = next;
		return CurrentPlaylist.Songs[next];
	}

	private static int GenerateNextSongId()
	{
		switch (CurrentPlaylist?.RepeatMode)
		{
			case RepeatMode.One:
				if (_currentSongIndex == -1) _currentSongIndex += 1;
				return CurrentPlaylist.Songs[_currentSongIndex];
			case RepeatMode.All when CurrentPlaylist.ShuffleMode == ShuffleMode.Off:
				_currentSongIndex = ++_currentSongIndex % CurrentPlaylist.Songs.Count;
				return CurrentPlaylist.Songs[_currentSongIndex];
			case RepeatMode.All when CurrentPlaylist.ShuffleMode == ShuffleMode.On:
				_currentSongIndex = Random.Shared.Next(CurrentPlaylist.Songs.Count);
				return CurrentPlaylist.Songs[_currentSongIndex];
			case RepeatMode.Once when _playlistTrackPlayCount < CurrentPlaylist.Songs.Count:
				if (_currentSongIndex + 1 >= CurrentPlaylist.Songs.Count)
					return 0;
				return CurrentPlaylist.Songs[++_currentSongIndex];
			case RepeatMode.Once when _playlistTrackPlayCount >= CurrentPlaylist.Songs.Count:
				return 0;
			default:
				return 0;
		}
	}

	private static int GetPreviousSong()
	{
		if (_indexInHistory <= 0 || _playbackHistory.Count == 0)
			return 0;
		_currentSongIndex = _playbackHistory[--_indexInHistory];
		return CurrentPlaylist.Songs[_currentSongIndex];
	}
}