using UnityEngine;

// 衝突相手の(速度×質量)が耐久値を超えたら破片に分解する
// 破片はBreakableを持たず、これ以上は割れない(無限分裂防止)
public class Breakable : MonoBehaviour
{
    public float durability = 5f;
    public int fragmentCount = 4;
    public float fragmentScale = 0.4f;
    public float explosionForce = 3f;

    void OnCollisionEnter(Collision collision)
    {
        float otherMass = collision.rigidbody != null ? collision.rigidbody.mass : 1f;
        float impactForce = collision.relativeVelocity.magnitude * otherMass;

        if (impactForce > durability)
            Break();
    }

    void Break()
    {
        for (int i = 0; i < fragmentCount; i++)
        {
            var fragment = GameObject.CreatePrimitive(PrimitiveType.Cube);
            fragment.transform.position = transform.position + Random.insideUnitSphere * 0.2f;
            fragment.transform.localScale = transform.localScale * fragmentScale;

            var rb = fragment.AddComponent<Rigidbody>();
            rb.AddExplosionForce(explosionForce, transform.position, 1f);
        }

        Destroy(gameObject);
    }
}
