# NEXUS-3D 1.4.1

- Remove the Voxelization and Batch Processing workspaces, dashboard shortcut, menu entries and keyboard shortcuts from the Windows app.
- Simplify the converter to a single-model workspace. Bedrock joint editing and current-pose schematic export remain available.

# NEXUS-3D 1.4.0

- Rotate individual Bedrock joints on X, Y and Z and reset each joint to its original pose.
- Export the current viewport pose to Sponge schematic with child transforms, visibility and selected skin. Keep the editable model intact.

# NEXUS-3D 1.3.0

- Select a Minecraft Java JAR with version.json to match JSON colors against its block textures and write its DataVersion. CLI users can pass --minecraft-jar.
- Compare texture pixels using Oklab, opacity and texture variation. Prefer full cubes and discover skins in common model subfolders.
- Open ZIP, JAR and MCPACK resources for schematic previews, including legacy block texture folders.

# NEXUS-3D 1.2.2

- Apply the target schematic size after resolving voxel JSON colors. Preserve occupied volume across mixed colors when shrinking and keep the source offset.
- Decode legacy slab materials, stair orientations, vines, nether brick fences and tripwire hooks.

# NEXUS-3D 1.2.1

- Fix RGBA channel decoding for Bedrock cubes and map voxel or material colors to valid schematic palette entries.
- Weight texture pixels by covered area and opacity, including fine patterns and transparent edges.

# NEXUS-3D 1.2.0

- Set a target longest edge for Bedrock-to-schematic conversions or resize an existing schematic. The other axes retain their proportions.
- Upscaling interpolates occupancy around neighboring blocks. Downscaling selects the block state with the largest overlap in each output cell.
- Texture sampling uses a clipped footprint on each UV face, alpha-weighted linear color averaging and Oklab palette matching.

## NEXUS-3D 1.1.1

- Convert textured Bedrock geometry to solid Minecraft schematics with automatic block color matching.
- Export schematics as Bedrock geometry with a companion PNG atlas and stored block states for reimport.
- Includes viewport, editor and plugin updates. Wavefront OBJ and MTL support has been removed.
