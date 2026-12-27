/* InterviewPilot Mic Bridge — load this script on your portal page.
   It overrides navigator.mediaDevices.getUserMedia so any audio-only request
   receives the assistant's synthesized reply from InterviewPilot's local bridge.
   If the portal also needs video, the video tracks are requested normally.
*/
(function (global) {
  'use strict';

  var BASE = 'http://127.0.0.1:17800';
  var DEFAULT_POLL_MS = 250;
  var DATA_POLL_MS = 20;

  var audioCtx = null;
  var destinationNode = null;
  var sources = [];
  var nextStartTime = null;
  var stopped = false;
  var lastStopVersion = null;
  var after = 0;
  var pollTimer = null;

  function parseHeaderName(name) {
    // Header names are case-insensitive in browsers.
    return name.toLowerCase();
  }

  function getHeader(response, name) {
    return response.headers.get(name);
  }

  function stopScheduled() {
    sources.forEach(function (source) {
      try { source.stop(); } catch (e) { }
    });
    sources = [];
    nextStartTime = null;
  }

  async function initAudio() {
    if (audioCtx) return audioCtx;

    var AudioContextClass = window.AudioContext || window.webkitAudioContext;
    audioCtx = new AudioContextClass();
    destinationNode = audioCtx.createMediaStreamAudioDestinationNode();
    await audioCtx.resume();

    // Learn the latest published sequence so we do not replay old audio.
    try {
      var health = await fetch(BASE + '/health');
      if (health.ok) {
        var state = await health.json();
        after = state.latest || 0;
        lastStopVersion = state.stop;
      }
    } catch (e) {
      // Ignore; we will pick up the latest sequence on the first poll.
    }

    return audioCtx;
  }

  async function scheduleWav(arrayBuffer) {
    if (stopped) return;

    var ctx = await initAudio();
    var buffer = await ctx.decodeAudioData(arrayBuffer);
    if (stopped) return;

    var startTime = Math.max(ctx.currentTime + 0.02, nextStartTime || ctx.currentTime + 0.02);
    var source = ctx.createBufferSource();
    source.buffer = buffer;
    source.connect(destinationNode);
    source.start(startTime);
    sources.push(source);
    nextStartTime = Math.max(startTime + buffer.duration, startTime + 0.02);
  }

  async function poll() {
    if (stopped) return;

    try {
      var response = await fetch(BASE + '/next.wav?after=' + encodeURIComponent(after));
      var stopVersionHeader = getHeader(response, 'X-InterviewPilot-Stop');

      if (stopVersionHeader !== null && stopVersionHeader !== lastStopVersion) {
        stopScheduled();
        lastStopVersion = stopVersionHeader;
      }

      if (response.status === 204) {
        pollTimer = setTimeout(poll, DEFAULT_POLL_MS);
        return;
      }

      if (response.status === 200) {
        var seq = parseInt(getHeader(response, 'X-InterviewPilot-Sequence'), 10);
        lastStopVersion = getHeader(response, 'X-InterviewPilot-Stop') || lastStopVersion;

        var arrayBuffer = await response.arrayBuffer();
        await scheduleWav(arrayBuffer);
        after = seq;
        pollTimer = setTimeout(poll, DATA_POLL_MS);
      }
    } catch (e) {
      pollTimer = setTimeout(poll, DEFAULT_POLL_MS);
    }
  }

  async function getStream() {
    if (!audioCtx) {
      await initAudio();
    }

    var stream = destinationNode.stream;

    if (!pollTimer) {
      pollTimer = setTimeout(poll, DEFAULT_POLL_MS);
    }

    return stream;
  }

  async function getStreamAndWait() {
    var stream = await getStream();
    return stream;
  }

  function stop() {
    stopped = true;
    stopScheduled();
    if (pollTimer) {
      clearTimeout(pollTimer);
      pollTimer = null;
    }
  }

  async function install() {
    var OriginalGUM = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);

    navigator.mediaDevices.getUserMedia = function (constraints) {
      if (!constraints || !constraints.audio) {
        return Promise.resolve(OriginalGUM(constraints));
      }

      var self = this;

      return InterviewPilotMicBridge.getStreamAndWait().then(function (audioStream) {
        if (constraints.video) {
          return Promise.all([
            Promise.resolve(audioStream),
            self.getUserMedia({ video: constraints.video })
          ]).then(function (pairs) {
            var tracks = [];
            for (var i = 0; i < pairs.length; i++) {
              if (pairs[i] && pairs[i].getAudioTracks) tracks.push.apply(tracks, pairs[i].getAudioTracks());
              if (pairs[i] && pairs[i].getVideoTracks) tracks.push.apply(tracks, pairs[i].getVideoTracks());
            }
            return new MediaStream(tracks);
          });
        }

        return audioStream;
      }).catch(function (error) {
        console.warn('InterviewPilotMicBridge could not provide audio:', error);
        return OriginalGUM(constraints);
      });
    };

    return Promise.resolve();
  }

  global.InterviewPilotMicBridge = {
    getStream: getStreamAndWait,
    install: install,
    stop: stop
  };

  // Auto-install unless the portal explicitly opts out.
  if (global.InterviewPilotMicBridgeAuto !== false) {
    install().catch(function (e) { console.warn('InterviewPilotMicBridge install failed:', e); });
  }
})(window);
