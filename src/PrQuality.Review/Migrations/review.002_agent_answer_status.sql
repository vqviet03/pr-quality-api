-- Agent answers are written in the background: the reply row exists while it is being answered.
ALTER TABLE review.agent_messages ADD COLUMN "Status" character varying(32) NOT NULL DEFAULT 'done';
ALTER TABLE review.agent_messages ADD COLUMN "RequestChange" boolean NOT NULL DEFAULT false;
