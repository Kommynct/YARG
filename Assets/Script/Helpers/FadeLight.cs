using UnityEngine;

namespace YARG.Helpers
{
    [RequireComponent(typeof(Light))]
    public class FadeLight : MonoBehaviour
    {
        [SerializeField]
        private float fadeOutRate = 2f;

        private Light lightComponent;
        private float startIntensity = 0f;

        private void Awake()
        {
            lightComponent = GetComponent<Light>();
            startIntensity = lightComponent.intensity;
            lightComponent.intensity = 0f;
        }

        private void Update()
        {
            if (lightComponent.intensity > 0f)
            {
                lightComponent.intensity -= Time.deltaTime * fadeOutRate;
            }
        }

        public void Play()
        {
            lightComponent.intensity = startIntensity;
        }
    }
}