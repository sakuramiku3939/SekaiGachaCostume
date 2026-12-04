using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Sekai.Core
{
	// 官方 head_optional 头饰按发型 faceId 调整位置/旋转/缩放的数据结构与控制器。
	[Serializable]
	public struct AccessoryTransform
	{
		public Vector3 pos;
		public Vector3 rot;
		public Vector3 scale;

		public AccessoryTransform(Vector3 pos, Vector3 rot, Vector3 scale)
		{
			this.pos = pos;
			this.rot = rot;
			this.scale = scale;
		}
	}

	[CreateAssetMenu(menuName = "CharacterAccessoryTransformData")]
	public class CharacterAccessoryTransformData : ScriptableObject
	{
		[SerializeField]
		private SerializedDictionary<string, AccessoryTransform> _faceIdAccessoryTransformDict =
			new SerializedDictionary<string, AccessoryTransform>();

		public AccessoryTransform GetAccessoryTransformData(string faceId)
		{
			if (_faceIdAccessoryTransformDict != null && !string.IsNullOrEmpty(faceId) &&
			    _faceIdAccessoryTransformDict.TryGetValue(faceId, out var data))
			{
				return data;
			}
			return new AccessoryTransform(Vector3.zero, Vector3.zero, Vector3.one);
		}

		public void SetTransformData(AccessoryTransform transformData, string faceId)
		{
			if (_faceIdAccessoryTransformDict == null)
			{
				_faceIdAccessoryTransformDict = new SerializedDictionary<string, AccessoryTransform>();
			}
			_faceIdAccessoryTransformDict[faceId] = transformData;
		}
	}

	public class CharacterAccessoryTransformController : MonoBehaviour
	{
		private GameObject _targetAccessoryObj;

		[SerializeField]
		private CharacterAccessoryTransformData _characterAccessoryTransformData;

		[HideInInspector]
		[SerializeField]
		private string _faceId = string.Empty;

		public void ApplyCharacterAccessoryTransformData(string faceId)
		{
			if (_characterAccessoryTransformData == null)
			{
				return;
			}
			_targetAccessoryObj = gameObject;
			_faceId = faceId ?? string.Empty;
			var data = _characterAccessoryTransformData.GetAccessoryTransformData(_faceId);
			SetTransform(data.pos, data.rot, data.scale);
		}

		private void SetTransform(Vector3 pos, Vector3 rot, Vector3 scale)
		{
			if (_targetAccessoryObj == null)
			{
				return;
			}
			transform.localPosition = pos;
			transform.localRotation = Quaternion.Euler(rot.x, rot.y, rot.z);
			transform.localScale = new Vector3(
				Math.Abs(scale.x),
				Math.Abs(scale.y),
				Math.Abs(scale.z));
		}
	}
}
