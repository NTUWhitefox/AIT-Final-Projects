# District pedestrian assets

The body meshes, skeletons and hairstyles are adapted from Quaternius Universal Base Characters Standard. The idle and walking animations are adapted from Quaternius Universal Animation Library Standard. Both source archives declare CC0 1.0 Universal.

- [Universal Base Characters Standard](https://quaternius.itch.io/universal-base-characters)
- [Universal Animation Library Standard](https://quaternius.itch.io/universal-animation-library)
- [CC0 1.0 Universal](https://creativecommons.org/publicdomain/zero/1.0/)

Project changes include clothing and bag geometry, age-specific silhouettes and gait, animation retargeting and grounding. The project uses the existing Kobo traffic preview's CC0-derived eye and hair textures. Unity applies the district palette and walking speeds during the district build.

To regenerate the eight FBX models, run Blender in background mode with the script at Tools/Blender/prepare_kobo_pedestrians.py. After the argument separator, pass the folder containing base.zip and motion.zip, an output folder, and --district. Copy the FBX files and PedestrianFit.json into this directory. The two remaining adult models are shared with the Kobo traffic preview.
