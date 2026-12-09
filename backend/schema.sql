-- Demo only. Apply once using a database migration account.
CREATE TABLE IF NOT EXISTS treatments (
 id text PRIMARY KEY, name text NOT NULL, price numeric(12,2) NOT NULL CHECK(price>=0),
 minutes integer NOT NULL CHECK(minutes BETWEEN 15 AND 480)
);
INSERT INTO treatments VALUES ('s1','Signature Facial',799,60),('s2','Hydrating Facial',1499,60),('s3','Skin Consultation',500,30) ON CONFLICT DO NOTHING;
CREATE TABLE IF NOT EXISTS appointments (
 id uuid PRIMARY KEY, treatment_id text NOT NULL REFERENCES treatments(id),
 alias text NOT NULL CHECK(length(alias) BETWEEN 1 AND 80),
 start_at timestamp NOT NULL, end_at timestamp NOT NULL CHECK(end_at>start_at),
 status text NOT NULL DEFAULT 'Pending' CHECK(status IN ('Pending','Confirmed','Completed','Cancelled')),
 created_at timestamptz NOT NULL DEFAULT now(),
 CONSTRAINT no_overlap EXCLUDE USING gist (tsrange(start_at,end_at,'[)') WITH &&) WHERE (status <> 'Cancelled')
);
-- The exclusion constraint intentionally models one shared clinic resource.
