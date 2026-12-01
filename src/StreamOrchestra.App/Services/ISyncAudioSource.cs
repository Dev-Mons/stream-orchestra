namespace StreamOrchestra.App.Services;

/// <summary>동기화 대상이 플레이어 소리를 내줄 수 있을 때 구현한다. 소리가 없어도 동기화는 동작한다.</summary>
public interface ISyncAudioSource
{
    event Action<int, SyncAudioChunk>? SyncAudioChunkReceived;

    void SetSyncAudioCapture(bool enabled);
}
