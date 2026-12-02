-- Screenshots of the screens a review or scan touched, taken by running the app on its mock data: [{name, status, evidenceIds}].
ALTER TABLE review.review_runs ADD COLUMN IF NOT EXISTS "ScreensJson" text NOT NULL DEFAULT '[]';
