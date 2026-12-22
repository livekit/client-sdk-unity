using System.Collections;
using LiveKit.PlayModeTests.Utils;
using LiveKit.Proto;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace LiveKit.PlayModeTests
{
    public class TrackTests
    {
        const string AudioTrackName = "test-audio-track";
        const string VideoTrackName = "test-video-track";

        static TrackPublishOptions AudioOptions() =>
            new TrackPublishOptions { Source = TrackSource.SourceMicrophone };

        static TrackPublishOptions VideoOptions() =>
            new TrackPublishOptions { Source = TrackSource.SourceCamera };

        static (TestRoomContext.ConnectionOptions publisher, TestRoomContext.ConnectionOptions subscriber) TwoPeers()
        {
            var publisher = TestRoomContext.ConnectionOptions.Default;
            publisher.Identity = "track-publisher";
            var subscriber = TestRoomContext.ConnectionOptions.Default;
            subscriber.Identity = "track-subscriber";
            return (publisher, subscriber);
        }

        [UnityTest, Category("E2E")]
        public IEnumerator PublishAudioTrack_UnpublishAndRepublish_Succeeds()
        {
            using var context = new TestRoomContext();
            yield return context.ConnectAll();
            Assert.IsNull(context.ConnectionError, context.ConnectionError);

            var room = context.Rooms[0];
            using var source = new SineWaveAudioSource();
            var track = LocalAudioTrack.CreateAudioTrack(AudioTrackName, source, room);

            var pub1 = room.LocalParticipant.PublishTrack(track, AudioOptions());
            yield return pub1;
            Assert.IsFalse(pub1.IsError, "first publish failed");

            var unpub = room.LocalParticipant.UnpublishTrack(track, stopOnUnpublish: false);
            yield return unpub;
            Assert.IsFalse(unpub.IsError, "unpublish failed");

            var pub2 = room.LocalParticipant.PublishTrack(track, AudioOptions());
            yield return pub2;
            Assert.IsFalse(pub2.IsError, "republish failed");
        }

        [UnityTest, Category("E2E")]
        public IEnumerator LocalAudioTrack_SetMute_TrueFalse_TogglesSourceMuteState()
        {
            using var context = new TestRoomContext();
            yield return context.ConnectAll();
            Assert.IsNull(context.ConnectionError, context.ConnectionError);

            var room = context.Rooms[0];
            using var source = new SineWaveAudioSource();
            var track = LocalAudioTrack.CreateAudioTrack(AudioTrackName, source, room);
            var pub = room.LocalParticipant.PublishTrack(track, AudioOptions());
            yield return pub;
            Assert.IsFalse(pub.IsError);

            Assert.IsFalse(source.Muted, "source should start unmuted");

            ((ILocalTrack)track).SetMute(true);
            Assert.IsTrue(source.Muted, "source should be muted after SetMute(true)");

            ((ILocalTrack)track).SetMute(false);
            Assert.IsFalse(source.Muted, "source should be unmuted after SetMute(false)");
        }

        [UnityTest, Category("E2E")]
        public IEnumerator RemoteTrack_GetStats_ReturnsNoError()
        {
            var (publisher, subscriber) = TwoPeers();
            using var context = new TestRoomContext(new[] { publisher, subscriber });
            yield return context.ConnectAll();
            Assert.IsNull(context.ConnectionError, context.ConnectionError);

            var publisherRoom = context.Rooms[0];
            var subscriberRoom = context.Rooms[1];

            using var source = new SineWaveAudioSource();
            var localTrack = LocalAudioTrack.CreateAudioTrack(AudioTrackName, source, publisherRoom);

            var subscribedExp = new Expectation(timeoutSeconds: 10f);
            IRemoteTrack receivedRemoteTrack = null;
            subscriberRoom.TrackSubscribed += (remoteTrack, publication, participant) =>
            {
                receivedRemoteTrack = remoteTrack;
                subscribedExp.Fulfill();
            };

            var pub = publisherRoom.LocalParticipant.PublishTrack(localTrack, AudioOptions());
            yield return pub;
            Assert.IsFalse(pub.IsError);

            source.Start();
            yield return subscribedExp.Wait();
            Assert.IsNull(subscribedExp.Error);

            // Give the RTP pipeline a moment to collect measurements.
            yield return new WaitForSeconds(1.5f);

            var statsInstruction = receivedRemoteTrack.GetStats();
            yield return statsInstruction;

            Assert.IsFalse(statsInstruction.IsError, statsInstruction.Error);
            Assert.IsNotNull(statsInstruction.Stats);

            var hasLocalCandidate = false;
            var hasRemoteCandidate = false;
            var hasCandidatePair = false;
            var hasTransport = false;
            RtcStats.Types.InboundRtp inboundRtp = null;
            foreach (var stat in statsInstruction.Stats)
            {
                switch (stat.StatsCase)
                {
                    case RtcStats.StatsOneofCase.LocalCandidate: hasLocalCandidate = true; break;
                    case RtcStats.StatsOneofCase.RemoteCandidate: hasRemoteCandidate = true; break;
                    case RtcStats.StatsOneofCase.CandidatePair: hasCandidatePair = true; break;
                    case RtcStats.StatsOneofCase.Transport: hasTransport = true; break;
                    case RtcStats.StatsOneofCase.InboundRtp: inboundRtp = stat.InboundRtp; break;
                }
            }

            Assert.IsTrue(hasLocalCandidate, "expected at least one LocalCandidate stat");
            Assert.IsTrue(hasRemoteCandidate, "expected at least one RemoteCandidate stat");
            Assert.IsTrue(hasCandidatePair, "expected at least one CandidatePair stat");
            Assert.IsTrue(hasTransport, "expected at least one Transport stat");
            Assert.IsNotNull(inboundRtp, "expected at least one InboundRtp stat");
            Assert.AreEqual("audio", inboundRtp.Stream.Kind);
        }

        [UnityTest, Category("E2E")]
        public IEnumerator RemoteTrackPublication_SetVideoQuality_DoesNotThrow()
        {
            var (publisher, subscriber) = TwoPeers();
            using var context = new TestRoomContext(new[] { publisher, subscriber });
            yield return context.ConnectAll();
            Assert.IsNull(context.ConnectionError, context.ConnectionError);

            var publisherRoom = context.Rooms[0];
            var subscriberRoom = context.Rooms[1];

            var videoSource = new TestVideoSource();
            var localTrack = LocalVideoTrack.CreateVideoTrack(VideoTrackName, videoSource, publisherRoom);

            // Video track uses a stub source that never pushes frames. TrackSubscribed may not
            // fire in that case, but the RemoteTrackPublication still propagates via TrackPublished.
            var publishedExp = new Expectation(timeoutSeconds: 10f);
            RemoteTrackPublication receivedPublication = null;
            subscriberRoom.TrackPublished += (publication, participant) =>
            {
                receivedPublication = publication;
                publishedExp.Fulfill();
            };

            var pub = publisherRoom.LocalParticipant.PublishTrack(localTrack, VideoOptions());
            yield return pub;
            Assert.IsFalse(pub.IsError);

            yield return publishedExp.Wait();
            Assert.IsNull(publishedExp.Error);
            Assert.IsNotNull(receivedPublication);

            Assert.DoesNotThrow(() => receivedPublication.SetVideoQuality(VideoQuality.Low));
            Assert.DoesNotThrow(() => receivedPublication.SetVideoQuality(VideoQuality.High));
        }

        [UnityTest, Category("E2E")]
        public IEnumerator RemoteTrackPublication_SetFecProtection_DoesNotThrow()
        {
            var (publisher, subscriber) = TwoPeers();
            using var context = new TestRoomContext(new[] { publisher, subscriber });
            yield return context.ConnectAll();
            Assert.IsNull(context.ConnectionError, context.ConnectionError);

            var publisherRoom = context.Rooms[0];
            var subscriberRoom = context.Rooms[1];

            var videoSource = new TestVideoSource();
            var localTrack = LocalVideoTrack.CreateVideoTrack(VideoTrackName, videoSource, publisherRoom);

            var publishedExp = new Expectation(timeoutSeconds: 10f);
            RemoteTrackPublication receivedPublication = null;
            subscriberRoom.TrackPublished += (publication, participant) =>
            {
                receivedPublication = publication;
                publishedExp.Fulfill();
            };

            // Publisher FEC only applies without simulcast.
            var options = VideoOptions();
            options.Simulcast = false;
            options.Fec = new FecProtection
            {
                Mode = FecProtectionMode.FecModeFixed,
                Level = FecProtectionLevel.FecLevelHigh,
            };
            var pub = publisherRoom.LocalParticipant.PublishTrack(localTrack, options);
            yield return pub;
            Assert.IsFalse(pub.IsError);

            yield return publishedExp.Wait();
            Assert.IsNull(publishedExp.Error);
            Assert.IsNotNull(receivedPublication);

            Assert.DoesNotThrow(() => receivedPublication.SetFecProtection(new FecProtection
            {
                Mode = FecProtectionMode.FecModeMinimum,
                Level = FecProtectionLevel.FecLevelLow,
            }));
            Assert.DoesNotThrow(() => receivedPublication.SetFecProtection(new FecProtection
            {
                Mode = FecProtectionMode.FecModeDisabled,
            }));
        }

        [UnityTest, Category("E2E")]
        public IEnumerator LocalTrackPublication_SetFecProtection_DoesNotThrow([Values(true, false)] bool flexFec)
        {
            var (publisher, subscriber) = TwoPeers();
            publisher.FlexFec = flexFec;
            subscriber.FlexFec = flexFec;
            // With dynacast on, the FFI applies the SFU's subscribed-quality updates through
            // RtpSender.set_parameters on its own thread. A concurrent SetFecProtection call can then
            // fail WebRTC's getParameters/setParameters transaction check. Keep the sender's
            // parameters owned by this test only.
            publisher.Dynacast = false;
            using var context = new TestRoomContext(new[] { publisher, subscriber });
            yield return context.ConnectAll();
            Assert.IsNull(context.ConnectionError, context.ConnectionError);

            var publisherRoom = context.Rooms[0];
            var subscriberRoom = context.Rooms[1];

            var publishedExp = new Expectation(timeoutSeconds: 10f);
            subscriberRoom.TrackPublished += (publication, participant) => publishedExp.Fulfill();

            var videoSource = new TestVideoSource();
            var localTrack = LocalVideoTrack.CreateVideoTrack(VideoTrackName, videoSource, publisherRoom);

            // Publisher FEC only applies without simulcast.
            var options = VideoOptions();
            options.Simulcast = false;
            var pub = publisherRoom.LocalParticipant.PublishTrack(localTrack, options);
            yield return pub;
            Assert.IsFalse(pub.IsError);

            yield return publishedExp.Wait();
            Assert.IsNull(publishedExp.Error);

            var localPublication = System.Linq.Enumerable.FirstOrDefault(publisherRoom.LocalParticipant.Tracks.Values);
            Assert.IsNotNull(localPublication);

            Assert.DoesNotThrow(() => localPublication.SetFecProtection(new FecProtection
            {
                Mode = FecProtectionMode.FecModeFixed,
                Level = FecProtectionLevel.FecLevelMedium,
            }));
            Assert.DoesNotThrow(() => localPublication.SetFecProtection(new FecProtection
            {
                Mode = FecProtectionMode.FecModeAdaptive,
            }));
            Assert.DoesNotThrow(() => localPublication.SetFecProtection(new FecProtection
            {
                Mode = FecProtectionMode.FecModeDisabled,
            }));
        }

        [UnityTest, Category("E2E")]
        public IEnumerator LocalTrackPublication_SetFecProtection_ThrowsInvalidOperation_AfterDisconnect()
        {
            using var context = new TestRoomContext();
            yield return context.ConnectAll();
            Assert.IsNull(context.ConnectionError, context.ConnectionError);

            var room = context.Rooms[0];
            var localTrack = LocalVideoTrack.CreateVideoTrack(VideoTrackName, new TestVideoSource(), room);
            var options = VideoOptions();
            options.Simulcast = false;
            var pub = room.LocalParticipant.PublishTrack(localTrack, options);
            yield return pub;
            Assert.IsFalse(pub.IsError);

            var localPublication = System.Linq.Enumerable.FirstOrDefault(room.LocalParticipant.Tracks.Values);
            Assert.IsNotNull(localPublication);

            room.Disconnect();

            Assert.Throws<System.InvalidOperationException>(() => localPublication.SetFecProtection(new FecProtection
            {
                Mode = FecProtectionMode.FecModeAdaptive,
            }));
        }

        [UnityTest, Category("E2E")]
        public IEnumerator RemoteTrackPublication_Unsubscribe_UpdatesFlagAndTriggersEvent()
        {
            var (publisher, subscriber) = TwoPeers();
            using var context = new TestRoomContext(new[] { publisher, subscriber });
            yield return context.ConnectAll();
            Assert.IsNull(context.ConnectionError, context.ConnectionError);

            var publisherRoom = context.Rooms[0];
            var subscriberRoom = context.Rooms[1];

            using var source = new SineWaveAudioSource();
            var localTrack = LocalAudioTrack.CreateAudioTrack(AudioTrackName, source, publisherRoom);

            var subscribedExp = new Expectation(timeoutSeconds: 10f);
            RemoteTrackPublication receivedPublication = null;
            subscriberRoom.TrackSubscribed += (remoteTrack, publication, participant) =>
            {
                receivedPublication = publication;
                subscribedExp.Fulfill();
            };

            var unsubscribedExp = new Expectation(timeoutSeconds: 10f);
            RemoteTrackPublication unsubscribedPublication = null;
            subscriberRoom.TrackUnsubscribed += (remoteTrack, publication, participant) =>
            {
                unsubscribedPublication = publication;
                unsubscribedExp.Fulfill();
            };

            var pub = publisherRoom.LocalParticipant.PublishTrack(localTrack, AudioOptions());
            yield return pub;
            Assert.IsFalse(pub.IsError);

            source.Start();
            yield return subscribedExp.Wait();
            Assert.IsNull(subscribedExp.Error);
            Assert.IsNotNull(receivedPublication);

            receivedPublication.SetSubscribed(false);
            Assert.IsFalse(receivedPublication.Subscribed);

            yield return unsubscribedExp.Wait();
            Assert.IsNull(unsubscribedExp.Error);
            Assert.AreSame(receivedPublication, unsubscribedPublication);
        }

        [UnityTest, Category("E2E")]
        public IEnumerator RemoteTrackPublication_PublisherMutesMic_UpdatesFlagAndTriggersEvent()
        {
            var (publisher, subscriber) = TwoPeers();
            using var context = new TestRoomContext(new[] { publisher, subscriber });
            yield return context.ConnectAll();
            Assert.IsNull(context.ConnectionError, context.ConnectionError);

            var publisherRoom = context.Rooms[0];
            var subscriberRoom = context.Rooms[1];

            using var source = new SineWaveAudioSource();
            var localTrack = LocalAudioTrack.CreateAudioTrack(AudioTrackName, source, publisherRoom);

            var subscribedExp = new Expectation(timeoutSeconds: 10f);
            subscriberRoom.TrackSubscribed += (_, _, _) => subscribedExp.Fulfill();

            var mutedExp = new Expectation(timeoutSeconds: 5f);
            TrackPublication mutedPublication = null;
            Participant mutedParticipant = null;
            subscriberRoom.TrackMuted += (publication, participant) =>
            {
                mutedPublication = publication;
                mutedParticipant = participant;
                mutedExp.Fulfill();
            };

            var unpublishedFired = false;
            subscriberRoom.TrackUnpublished += (_, _) => unpublishedFired = true;

            var pub = publisherRoom.LocalParticipant.PublishTrack(localTrack, AudioOptions());
            yield return pub;
            Assert.IsFalse(pub.IsError);

            source.Start();
            yield return subscribedExp.Wait();
            Assert.IsNull(subscribedExp.Error);

            ((ILocalTrack)localTrack).SetMute(true);

            yield return mutedExp.Wait();
            Assert.IsNull(mutedExp.Error, "expected TrackMuted to fire on remote mute");
            Assert.IsNotNull(mutedPublication);
            Assert.AreEqual(publisher.Identity, mutedParticipant.Identity);
            Assert.IsTrue(mutedPublication.Muted, "publication.Muted should be true after remote mute");
            Assert.IsFalse(unpublishedFired, "TrackUnpublished must not fire on remote mute");
            Assert.IsTrue(
                subscriberRoom.RemoteParticipants[publisher.Identity].Tracks.ContainsKey(mutedPublication.Sid),
                "publication should still be tracked after remote mute");
        }

        [UnityTest, Category("E2E")]
        public IEnumerator RemoteTrackPublication_PublisherDisablesCamera_UpdatesFlagAndTriggersEvent()
        {
            var (publisher, subscriber) = TwoPeers();
            using var context = new TestRoomContext(new[] { publisher, subscriber });
            yield return context.ConnectAll();
            Assert.IsNull(context.ConnectionError, context.ConnectionError);

            var publisherRoom = context.Rooms[0];
            var subscriberRoom = context.Rooms[1];

            var videoSource = new TestVideoSource();
            var localTrack = LocalVideoTrack.CreateVideoTrack(VideoTrackName, videoSource, publisherRoom);

            // TestVideoSource (pushFrames=false) never pushes frames, so TrackSubscribed may not fire on the
            // subscriber. The RemoteTrackPublication still propagates via TrackPublished.
            var publishedExp = new Expectation(timeoutSeconds: 10f);
            subscriberRoom.TrackPublished += (_, _) => publishedExp.Fulfill();

            var mutedExp = new Expectation(timeoutSeconds: 5f);
            TrackPublication mutedPublication = null;
            Participant mutedParticipant = null;
            subscriberRoom.TrackMuted += (publication, participant) =>
            {
                mutedPublication = publication;
                mutedParticipant = participant;
                mutedExp.Fulfill();
            };

            var unpublishedFired = false;
            subscriberRoom.TrackUnpublished += (_, _) => unpublishedFired = true;

            var pub = publisherRoom.LocalParticipant.PublishTrack(localTrack, VideoOptions());
            yield return pub;
            Assert.IsFalse(pub.IsError);

            yield return publishedExp.Wait();
            Assert.IsNull(publishedExp.Error);

            ((ILocalTrack)localTrack).SetMute(true);

            yield return mutedExp.Wait();
            Assert.IsNull(mutedExp.Error, "expected TrackMuted to fire on remote camera disable");
            Assert.IsNotNull(mutedPublication);
            Assert.AreEqual(publisher.Identity, mutedParticipant.Identity);
            Assert.AreEqual(TrackKind.KindVideo, mutedPublication.Kind);
            Assert.IsTrue(mutedPublication.Muted, "publication.Muted should be true after remote camera disable");
            Assert.IsFalse(unpublishedFired, "TrackUnpublished must not fire on remote camera disable");
            Assert.IsTrue(
                subscriberRoom.RemoteParticipants[publisher.Identity].Tracks.ContainsKey(mutedPublication.Sid),
                "publication should still be tracked after remote camera disable");
        }

        [UnityTest, Category("E2E")]
        public IEnumerator RemoteTrack_SetEnabled_FalseAndTrue_DoesNotThrow()
        {
            var publisher = TestRoomContext.ConnectionOptions.Default;
            publisher.Identity = "enable-remote-publisher";
            var subscriber = TestRoomContext.ConnectionOptions.Default;
            subscriber.Identity = "enable-remote-subscriber";

            using var context = new TestRoomContext(new[] { publisher, subscriber });
            yield return context.ConnectAll();
            Assert.IsNull(context.ConnectionError, context.ConnectionError);

            var publisherRoom = context.Rooms[0];
            var subscriberRoom = context.Rooms[1];

            using var source = new SineWaveAudioSource();
            var localTrack = LocalAudioTrack.CreateAudioTrack("enable-remote-audio", source, publisherRoom);

            var subscribedExp = new Expectation(timeoutSeconds: 10f);
            IRemoteTrack receivedRemoteTrack = null;
            subscriberRoom.TrackSubscribed += (remoteTrack, publication, participant) =>
            {
                receivedRemoteTrack = remoteTrack;
                subscribedExp.Fulfill();
            };

            var pub = publisherRoom.LocalParticipant.PublishTrack(
                localTrack,
                new TrackPublishOptions { Source = TrackSource.SourceMicrophone });
            yield return pub;
            Assert.IsFalse(pub.IsError);

            source.Start();
            yield return subscribedExp.Wait();
            Assert.IsNull(subscribedExp.Error);
            Assert.IsNotNull(receivedRemoteTrack);

            Assert.DoesNotThrow(() => receivedRemoteTrack.SetEnabled(false));
            Assert.DoesNotThrow(() => receivedRemoteTrack.SetEnabled(true));
        }
    }
}
