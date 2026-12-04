using System;
using UTJ;

namespace Sekai
{
	// 官方角色 3D AssetBundle 内头发、裙摆与配饰物理骨骼组件（继承 UTJ.SpringBone）。
	public class SekaiSpringBone : SpringBone
	{
		[Flags]
		public enum ColliderFlag
		{
			Hip = 1,
			Chest = 2,
			L_Arm = 4,
			R_Arm = 8,
			L_Elbow = 0x10,
			R_Elbow = 0x20
		}

		public ColliderFlag colliderFlag;
	}
}
