# NEXUS-3D 1.2.0

- Set a target longest edge for Bedrock-to-schematic conversions or resize an existing schematic. The other axes retain their proportions.
- Upscaling interpolates occupancy around neighboring blocks. Downscaling selects the block state with the largest overlap in each output cell.
- Texture sampling uses a clipped footprint on each UV face, alpha-weighted linear color averaging and Oklab palette matching.

## NEXUS-3D 1.1.1

- Convert textured Bedrock geometry to solid Minecraft schematics with automatic block color matching.
- Export schematics as Bedrock geometry with a companion PNG atlas and stored block states for reimport.
- Includes viewport, editor and plugin updates. Wavefront OBJ and MTL support has been removed.
