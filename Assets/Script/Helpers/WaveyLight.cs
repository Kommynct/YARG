using UnityEngine;

namespace YARG.Helpers
{
    [RequireComponent(typeof(Light))]
    public class WaveyLight : MonoBehaviour
    {
        private Light lightComponent;
        private float startIntensity = 0f;

        private void Awake()
        {
            lightComponent = GetComponent<Light>();
            startIntensity = lightComponent.intensity;
        }

        private void Update()
        {
            lightComponent.intensity = startIntensity +
                Mathf.Sin(Time.time * 30f) * 0.075f +
                Mathf.Sin(Time.time * 40f) * 0.075f;
        }
    }
}