Place your audio file here:

  MikuBeam.wav   — the Miku Beam song (must be WAV format, not MP3)

IMPORTANT — timing BEAM_DELAY in MikuBeamLogic.cs:
  Open your WAV in Audacity (free) and find the exact timestamp (in seconds)
  where "MIKU MIKU BEAM!" is shouted. Set BEAM_DELAY to that number.

  Example: if the shout happens at 8.2 seconds into the track, change:
    private const float BEAM_DELAY = 8.2f;

The laser will fire at exactly that moment.

To convert an MP3 to WAV:
  - Open in Audacity → File → Export → Export as WAV
  - Or use any free online converter (e.g. cloudconvert.com)
